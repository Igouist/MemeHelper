# 用 agent 批次匯入

手邊累積一資料夾的圖，一張張用手機分享太慢。這份文件寫給本機的 agent 照著做：agent 看圖草擬關鍵字，你審過，agent 再逐張呼叫上傳 API。

人工審核那一步不能省。關鍵字是你自己搜尋時會打的詞，agent 猜的不一定是你會打的。

## 開始之前

- 服務要在跑，`GET /api/status` 有回應。
- agent 看圖時，圖片會送到它使用的模型服務。對話截圖、含個資的圖先挑出來，別放進匯入資料夾。
- 第一輪只做 20 張，看關鍵字風格對不對，再決定要不要調整這份文件或補充說明給 agent。

交給 agent 時這樣說就夠了：

> 照 `docs/guide/agent-import.md` 處理 `<匯入資料夾>`，API 在 `http://<主機>:5090`，這次只做前 20 張。

## 資料夾結構

```
<匯入資料夾>/
├─ inbox/              要匯入的圖，只看這一層
├─ done/               上傳成功或已經收過的圖，agent 搬過來
├─ import.csv          agent 草擬、你審
└─ import-result.csv   每一張的處理結果
```

重跑是安全的：`done/` 裡的不會再處理；同一張圖又被放回 `inbox/`，伺服器也會回 409。

## 流程

### 1. 盤點與預查（agent）

對 `inbox/` 裡每個檔案，**不填關鍵字**呼叫上傳 API。伺服器先驗檔案、再查重、最後才檢查關鍵字，所以這一步不會新增任何東西：

| 回應 | 意思 | 處理 |
|---|---|---|
| 409 | 已經收過，`existingId` 是既有編號 | 記到 `import-result.csv`（status `exists`），搬到 `done/`，不草擬關鍵字 |
| 400，錯誤在 `keywords` | 新圖，檔案合格 | 進入下一步 |
| 400，錯誤在 `file` | 檔案本身不收 | 記下原因，留在 `inbox/` |

檔案不收的常見原因：

- 格式不是 jpg 或 png，例如 HEIC、WebP、GIF。
- 副檔名是 `.jpg`，內容其實是 WebP。網路下載的圖很常這樣，伺服器會檢查檔頭。
- 超過 10 MB。

這些列給使用者決定要不要轉檔，不要自己轉。

### 2. 草擬關鍵字（agent）

先呼叫 `GET /api/memes`，讀現有梗圖的關鍵字，模仿它們的長度與用詞。

接著寫 `import.csv`，UTF-8，三欄：

```csv
file,keywords,note
a.jpg,不想上班、星期一、累、躺平,
b.png,好喔、敷衍、已讀,圖上小字看不清楚
c.jpg,,看不出用途
```

- `file`：`inbox/` 下的檔名。
- `keywords`：用頓號「、」分隔。伺服器把 `,`、`，`、`、` 都當分隔符號，用頓號是為了 CSV 不必加引號。
- `note`：不確定的地方。猜的東西寫在這裡，不寫進 `keywords`。

關鍵字怎麼寫。搜尋時，輸入以空白切成多個詞，每個詞都要是某個關鍵字的子字串，所以要從使用者「會打什麼」去想：

1. **圖上的字**：主要台詞照抄，一句一個關鍵字。簡體字轉成繁體，搜尋時打的是繁體，簡體比對不到。
2. **什麼時候會用**：情緒或情境，例如「無言」「傻眼」「準時下班」。這類最重要，挑兩到四個。
3. **畫面主體**：看得出來的角色、動物、動作。認不出來就不寫。
4. 每張三到八個。不寫「梗圖」「圖片」「搞笑」這類每張都適用的詞，搜尋時會全部命中。
5. 關鍵字裡不能有逗號或頓號。
6. 看不懂的圖，`keywords` 留空，`note` 寫原因，讓使用者自己填。

看圖若只為了想關鍵字，可以先縮小再看，省 token。上傳的仍是原檔。

寫完 `import.csv` 就**停下來**，告訴使用者檔案好了、有幾張、哪幾張留空。等使用者明確說可以上傳，不要自己接著做。

### 3. 審核（你）

打開 `import.csv`：

- 改關鍵字，加上你自己會打的詞。
- 不想匯入的，整行刪掉或清空 `keywords`。
- `note` 看完可以不管，上傳時不會用到。

改完跟 agent 說「上傳」。

### 4. 上傳（agent）

逐行處理，一次一張，不要平行：

- `keywords` 空的跳過，檔案留在 `inbox/`。
- 檔案已經不在 `inbox/`，跳過並記錄。
- 呼叫上傳 API，帶上 `keywords`：

| 回應 | 處理 |
|---|---|
| 201 | 比對回應的 `keywords` 與 CSV 是否一致（出現亂碼就停下來回報），記下 `id`，搬到 `done/` |
| 409 | 審核期間已經從別處收過。記下 `existingId`，搬到 `done/`。關鍵字不會合併，要補就用 Telegram 的 `/add 編號 關鍵字` 或 `POST /api/memes/{id}/keywords` |
| 400 | 留在 `inbox/`，記下 `errors` 的內容 |
| 連不上、5xx | 停下來回報，不要繼續 |

每處理完一行就附加一列到 `import-result.csv`，中斷後重跑看得出做到哪：

```csv
file,status,id,message
a.jpg,created,57,
b.png,exists,12,
d.jpg,invalid,,檔案內容不是 jpg
```

### 5. 回報（agent）

- 新增幾張、已經收過幾張、失敗幾張與原因。
- 新增的編號，讓使用者在 Telegram 用 `/info 編號` 抽查幾張。
- 全部處理完，把 `import.csv` 改名成 `import-<yyyyMMdd>.csv` 留存，下一輪從新的 `import.csv` 開始。

## 呼叫範例

預查，不帶 `keywords`：

```bash
curl -s -w "\n%{http_code}\n" -F "file=@inbox/a.jpg" http://<主機>:5090/api/memes
```

上傳。關鍵字用 `--form-string`，避免開頭是 `@` 或 `<` 的值被 curl 當成檔案：

```bash
curl -s -w "\n%{http_code}\n" -F "file=@inbox/a.jpg" --form-string "keywords=不想上班、星期一" http://<主機>:5090/api/memes
```

Windows PowerShell 5.1 的 `curl` 是別的指令的別名，要打 `curl.exe`。

回應長這樣：

```jsonc
// 201
{ "id": 57, "extension": "jpg", "isEnabled": true, "keywords": ["不想上班", "星期一"], ... }

// 409
{ "title": "圖片已存在", "status": 409, "detail": "與編號 12 內容相同", "existingId": 12 }

// 400
{ "title": "One or more validation errors occurred.", "status": 400, "errors": { "keywords": ["至少要一個關鍵字"] } }
```

## 匯錯了

- 關鍵字打錯：Telegram 的 `/add`、`/del`，或 API 的關鍵字端點。
- 整張不該匯：`DELETE /api/memes/{id}`，或先 `POST /api/memes/{id}/disable` 停用，之後再決定。
