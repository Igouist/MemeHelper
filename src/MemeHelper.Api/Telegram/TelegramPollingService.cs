using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Polling;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace MemeHelper.Api.Telegram;

/// <summary>
/// 用 long polling 向 Telegram 拉更新，只需要對外的 HTTPS 連線，不必開對內 port（ADR 0002）。
/// </summary>
public sealed class TelegramPollingService(
    ITelegramBotClient bot,
    MemeBotHandler handler,
    PollingHealth health,
    TimeProvider clock,
    ILogger<TelegramPollingService> logger) : BackgroundService
{
    /// <summary>ReceiveAsync 整個失敗（例如開機時網路還沒好、token 無效）後，隔多久重新開始。</summary>
    private static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(10);

    /// <summary>單次 getUpdates 失敗後的退避。Telegram.Bot 失敗後會立刻重試（實測約 0.2 秒一次），斷網時要自己放慢。</summary>
    private static readonly TimeSpan ErrorBackoff = TimeSpan.FromSeconds(5);

    /// <summary>網路層面的失敗連續到這個次數才記 Error，之前只記 Warning。</summary>
    private const int TransientErrorThreshold = 3;

    // HandleErrorAsync 只會從 polling 迴圈依序呼叫，不必上鎖。
    private int consecutiveFailures;
    private DateTimeOffset? successSeenAtLastFailure;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = new ReceiverOptions
        {
            AllowedUpdates = [UpdateType.Message],
            // 服務停機期間累積的查詢都已過時，重啟後不該補回。
            DropPendingUpdates = true,
        };

        // DropPendingUpdates 的第一次 getUpdates 不在 Telegram.Bot 的錯誤處理迴圈內，失敗會直接從
        // ReceiveAsync 拋出。不接住的話 BackgroundService 會停掉整個 host，連區網後台一起死，
        // 所以這裡自己重試：polling 壞了只影響 bot，後台照常。
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                logger.LogInformation("Telegram long polling 開始");
                await bot.ReceiveAsync(HandleUpdateAsync, HandleErrorAsync, options, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Telegram polling 中斷，{Delay} 秒後重新開始", RestartDelay.TotalSeconds);
                await Task.Delay(RestartDelay, clock, stoppingToken);
            }
        }
    }

    private async Task HandleUpdateAsync(ITelegramBotClient _, Update update, CancellationToken ct)
    {
        if (update.Message is not { } message || IncomingMessage.From(message) is not { } incoming)
        {
            return;
        }

        try
        {
            switch (incoming)
            {
                case IncomingMessage.Text text:
                    await handler.HandleTextAsync(text.UserId, text.ChatId, text.Content, ct);
                    break;
                case IncomingMessage.Image image:
                    await handler.HandleImageAsync(image.UserId, image.ChatId, image.FileId, image.FileName, image.IsPhoto, image.Caption, ct);
                    break;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // 單則訊息處理失敗不能讓 polling 停掉。
            logger.LogError(ex, "處理訊息 {MessageId} 失敗", message.Id);
        }
    }

    private async Task HandleErrorAsync(ITelegramBotClient _, Exception exception, CancellationToken ct)
    {
        // 失敗之間只要成功過一次（PollingHealth 的時間變了）就重新計算。
        var lastSuccess = health.LastSuccessAt;
        if (lastSuccess != successSeenAtLastFailure)
        {
            consecutiveFailures = 0;
            successSeenAtLastFailure = lastSuccess;
        }

        consecutiveFailures++;

        // 連線被悄悄斷掉時那次 getUpdates 會等滿 HttpClient.Timeout 才逾時，偶爾一次是正常的，
        // 記一行 Warning 就好。Telegram 回的錯誤（ApiRequestException，例如 401、409）不會自己好，直接記 Error。
        if (exception is RequestException and not ApiRequestException && consecutiveFailures < TransientErrorThreshold)
        {
            logger.LogWarning(
                "Telegram polling 暫時失敗（連續第 {Count} 次），{Delay} 秒後重試：{Reason}",
                consecutiveFailures, ErrorBackoff.TotalSeconds, exception.Message);
        }
        else
        {
            logger.LogError(exception, "Telegram polling 發生錯誤（連續第 {Count} 次）", consecutiveFailures);
        }

        if (exception is RequestException)
        {
            await Task.Delay(ErrorBackoff, clock, ct);
        }
    }
}
