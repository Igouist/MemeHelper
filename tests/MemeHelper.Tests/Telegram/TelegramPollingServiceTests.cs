using MemeHelper.Api.Configuration;
using MemeHelper.Api.Database;
using MemeHelper.Api.Features.Memes;
using MemeHelper.Api.Features.Search;
using MemeHelper.Api.Telegram;
using MemeHelper.Tests.Support;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Requests.Abstractions;
using Telegram.Bot.Types;

namespace MemeHelper.Tests.Telegram;

public class TelegramPollingServiceTests
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(5);

    private readonly ITelegramBotClient bot = Substitute.For<ITelegramBotClient>();
    private readonly FakeTimeProvider clock = new();
    private readonly RecordingLogger<TelegramPollingService> logger = new();

    [Fact]
    public async Task ExecuteAsync_啟動時getUpdates就失敗_應記錄後等待再重試而非讓服務結束()
    {
        bot.SendRequest(Arg.Any<IRequest<Update[]>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new ApiRequestException("Unauthorized", 401));
        using var cts = new CancellationTokenSource();
        var service = Service();

        await service.StartAsync(cts.Token);
        WaitForCalls(1);
        AdvanceUntilCalls(2, TimeSpan.FromSeconds(10));
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);

        service.ExecuteTask!.IsFaulted.Should().BeFalse();
        CallCount().Should().BeGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task ExecuteAsync_polling中持續失敗_應每五秒才重試一次()
    {
        var calls = 0;
        bot.SendRequest(Arg.Any<IRequest<Update[]>>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                // 第一次是 DropPendingUpdates 的呼叫，讓它成功；之後的 polling 一律失敗。
                calls++;
                return calls == 1 ? Task.FromResult(Array.Empty<Update>()) : throw new RequestException("Network is unreachable");
            });
        using var cts = new CancellationTokenSource();
        var service = Service();

        await service.StartAsync(cts.Token);
        WaitForCalls(2);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        var beforeAdvance = CallCount();
        AdvanceUntilCalls(beforeAdvance + 1, TimeSpan.FromSeconds(5));
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);

        beforeAdvance.Should().Be(2);
        service.ExecuteTask!.IsFaulted.Should().BeFalse();
    }

    [Fact]
    public async Task HandleErrorAsync_polling偶爾逾時一次_應只記警告不記錯誤()
    {
        FailPollingWith(_ => new RequestException("Bot API Request timed out", new TaskCanceledException()), failures: 1);
        using var cts = new CancellationTokenSource();
        var service = Service();

        await service.StartAsync(cts.Token);
        WaitForCalls(2);
        WaitForLog(LogLevel.Warning);
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);

        logger.Has(LogLevel.Warning, "Bot API Request timed out").Should().BeTrue();
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task HandleErrorAsync_polling連續失敗三次_第三次應記錯誤()
    {
        FailPollingWith(_ => new RequestException("Network is unreachable"), failures: int.MaxValue);
        using var cts = new CancellationTokenSource();
        var service = Service();

        await service.StartAsync(cts.Token);
        AdvanceUntil(() => logger.Entries.Any(e => e.Level == LogLevel.Error), ErrorBackoff);
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);

        logger.Entries.Where(e => e.Level is LogLevel.Warning or LogLevel.Error).Select(e => e.Level)
            .Should().StartWith([LogLevel.Warning, LogLevel.Warning, LogLevel.Error]);
    }

    [Fact]
    public async Task HandleErrorAsync_中間成功過一次_應重新計算連續失敗()
    {
        // 1：DropPendingUpdates 成功；2、3：失敗；4：成功；5、6：失敗；之後成功。
        var calls = 0;
        var health = new PollingHealth(clock);
        bot.SendRequest(Arg.Any<IRequest<Update[]>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls++;
                if (calls is 2 or 3 or 5 or 6)
                {
                    throw new RequestException("Network is unreachable");
                }

                health.MarkSuccess();
                return calls > 6 ? Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()).ContinueWith(_ => Array.Empty<Update>(), TaskScheduler.Default) : Task.FromResult(Array.Empty<Update>());
            });
        using var cts = new CancellationTokenSource();
        var service = Service(health);

        await service.StartAsync(cts.Token);
        AdvanceUntilCalls(7, ErrorBackoff);
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);

        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(4);
        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Error);
    }

    [Fact]
    public async Task HandleErrorAsync_Telegram回409_第一次就應記錯誤()
    {
        FailPollingWith(_ => new ApiRequestException("Conflict: terminated by other getUpdates request", 409), failures: 1);
        using var cts = new CancellationTokenSource();
        var service = Service();

        await service.StartAsync(cts.Token);
        WaitForCalls(2);
        WaitForLog(LogLevel.Error);
        await cts.CancelAsync();
        await service.StopAsync(CancellationToken.None);

        logger.Entries.Should().NotContain(e => e.Level == LogLevel.Warning);
    }

    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(5);

    private TelegramPollingService Service(PollingHealth? health = null) =>
        new(bot, Handler(), health ?? new PollingHealth(clock), clock, logger);

    /// <summary>第一次（DropPendingUpdates）成功，接著 failures 次失敗，之後掛著等取消，免得空轉。</summary>
    private void FailPollingWith(Func<int, Exception> error, int failures)
    {
        var calls = 0;
        bot.SendRequest(Arg.Any<IRequest<Update[]>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls++;
                if (calls == 1)
                {
                    return Task.FromResult(Array.Empty<Update>());
                }

                if (calls - 1 <= failures)
                {
                    throw error(calls);
                }

                return Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>()).ContinueWith(_ => Array.Empty<Update>(), TaskScheduler.Default);
            });
    }

    private void WaitForLog(LogLevel level) =>
        SpinWait.SpinUntil(() => logger.Entries.Any(e => e.Level == level), WaitLimit).Should().BeTrue($"expected a {level} log entry");

    private void AdvanceUntil(Func<bool> condition, TimeSpan step) =>
        SpinWait.SpinUntil(
            () =>
            {
                clock.Advance(step);
                return condition();
            },
            WaitLimit).Should().BeTrue("expected condition after advancing the clock");

    /// <summary>這些測試不會收到任何訊息，handler 只要能建構就好。</summary>
    private static MemeBotHandler Handler()
    {
        var repository = Substitute.For<IMemeRepository>();
        return new MemeBotHandler(
            repository,
            new MemeSearch(repository),
            Substitute.For<IImageStore>(),
            Substitute.For<IBotMessenger>(),
            Options.Create(new TelegramOptions { BotToken = "x", AllowedUserIds = [1] }),
            Options.Create(new SearchOptions()),
            NullLogger<MemeBotHandler>.Instance);
    }

    private int CallCount() => bot.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(ITelegramBotClient.SendRequest));

    private void WaitForCalls(int count) =>
        SpinWait.SpinUntil(() => CallCount() >= count, WaitLimit).Should().BeTrue($"expected at least {count} SendRequest calls");

    /// <summary>
    /// 服務要等例外進到 catch 才會向假時鐘註冊計時器，單次 Advance 可能搶在它之前而永遠不觸發，
    /// 所以邊等邊推進：計時器晚建立也會被下一次推進叫醒。
    /// </summary>
    private void AdvanceUntilCalls(int count, TimeSpan step) =>
        SpinWait.SpinUntil(
            () =>
            {
                clock.Advance(step);
                return CallCount() >= count;
            },
            WaitLimit).Should().BeTrue($"expected at least {count} SendRequest calls after advancing the clock");
}
