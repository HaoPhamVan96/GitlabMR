# GitLabMR – hướng dẫn cho agent

Công cụ desktop (.NET 8 + Photino, giao diện là 1 file `GitLabMR/ui.html` nhúng vào exe) giúp: tạo / merge MR GitLab hàng loạt, tạo branch hàng loạt, và **Auto flow** cho Gerrit (tab Gerrit → ⚡ Auto).
Repo: https://github.com/HaoPhamVan96/GitlabMR · Windows là nền chính, macOS chỉ chip M (osx-arm64).

## Cấu trúc (thư mục `GitLabMR/`)
| File | Việc |
|---|---|
| `Program.cs` | Khởi động, single-instance (mutex), tray, đóng ✕ = ẩn xuống khay |
| `AppHost.cs` | Cầu nối UI ↔ C#: `switch` nhận message (`run`, `autoSave`, `proxyPush`, `pipeRun`…), `Send(...)` gửi lên UI |
| `AppConfig.cs` | Cấu hình `%APPDATA%\GitLabMR\config.json` (`Workspace` – có `ReadOnly` khi token GitLab không có scope `api`, `AutoFlow`, `ProxyProfile`, `ArgoMap`). Token lưu mã hoá (DPAPI / Keychain) |
| `AutoRunner.cs` | Auto: vòng Gerrit (+2 & submit, resolve comment, −2/+1…) + vòng GitLab (tạo/merge MR, theo dõi pipeline), thông báo Zalo (`AlertAsync` / `NotifyAsync` / `ChannelsAsync`) |
| `GerritClient.cs`, `GitLabClient.cs`, `GerritReview.cs`, `MrWorkflow.cs` | API client + luồng tạo/merge MR |
| `ConflictFixer.cs` | Auto-fix conflict bằng Claude Code CLI (chỉ cho branch đích `testing2`) |
| `ZaloBot.cs`, `Zalo.cs` | Zalo Bot: gửi tin, nghe lệnh (`<branch> <OTP>`, `merge …`), bot "đanh đá" |
| `XlsxGuard.cs` | −2 change có file Excel sinh bằng code (tránh Black Duck) |
| `ArgoClient.cs`, `ArgoWatch.cs` | Argo CD (chỉ đọc): theo dõi deploy sau pipeline pass + canh pod liên tục |
| `UiPipes.cs` | Panel **Pipeline**: gom theo "lượt" (`PipeRound.Group`: cùng khoá + cùng workspace trong 30 phút = 1 lượt, vd Proxy nhiều repo), poll 5 giây, song song, lưu `%APPDATA%\GitLabMR\pipelines\<wsId>.json`. Số `#` = IID pipeline (`GlPipeline.Num`). 1 pipeline (cùng repo + cùng pipeline id) chỉ ở 1 lượt (`DedupeRounds`, chạy khi nạp file / Old pipeline xong / vòng theo dõi): lượt mới mà mọi pipeline đã có trong 1 lượt cũ thì bỏ lượt mới, đưa lượt cũ lên đầu; trùng một phần thì lượt mới giữ dòng, lượt cũ bỏ dòng trùng (hết dòng thì xoá lượt). Nút **Old pipeline** (lấy pipeline có sẵn, mặc định 3 ngày) / **New pipeline** (tạo mới). Pipeline kẹt `canceling` mà không còn job nào running / pending thì coi là `canceled` (job cũng có thể kẹt `canceling`, vd coverity: tính là đã dừng). Trong lượt: fail lên đầu; tiêu đề lượt hiện `N failed · N running · N pass`; thanh Re-run thu vào nút `Re-run ▾` ở tiêu đề lượt; dòng `For N ticked repos:` cho biết Old / New pipeline áp dụng cho repo đang tick |
| `ProxyFlow.cs` | **Cập nhật proxy**: thả 1 file → Gerrit change → +2/Submit → chờ sync → merge GitLab → pipeline (chạy song song nhiều repo). Workspace GitLab: lấy ở ⚡ Auto → GitLab nếu đã chọn (không cần branch đích của Auto, mỗi proxy có branch đích riêng), chưa chọn thì tự tìm workspace GitLab đã cache có đúng 1 repo khớp (`ProxyGitLab`) |
| `ScheduleMerge.cs` | **Hẹn giờ merge** (nút ⏰ cạnh Tạo MR): chụp repo + nguồn → đích + tuỳ chọn, lưu `%APPDATA%\GitLabMR\scheduled.json`, vòng 10 giây chạy đúng giờ (chỉ cửa sổ giữ khoá Auto), không chặn khi source có commit mới (hẹn trước rồi đẩy thêm vẫn merge hết), trễ ≤ 10 phút tự chạy / hơn thì hỏi, nhắc Zalo trước 5 phút |
| (trong `UiPipes.cs`) **Báo pipeline xong** | `AppConfig.PipeNotify` (branch, mặc định `prod`, trống = tắt) + `PipeNotifyWindow` (khung giờ quét `HH:mm-HH:mm`, trống = cả ngày). `StartBranchWatch` mỗi 60 giây hỏi pipeline mới nhất của repo ★ trong từng workspace GitLab (token chỉ đọc cũng được, bắt cả pipeline người khác chạy); trong khung giờ, repo nào đã thấy pipeline hôm nay thì theo dõi tới khi xong rồi thôi quét (`_bwDone`). `NotifyPipeDoneAsync` báo toast + Zalo chung của Auto (`ZaloWsFor`), mỗi lượt 1 tin, chỉ cửa sổ giữ khoá Auto báo Zalo. Ô `#pipeNotify` + `#pipeWin` ở đầu panel Pipeline |
| `VersionWatch.cs`, `WebLogin.cs` | **Bản đã lên môi trường chưa** (khỏi xem Argo): pipeline pass ở branch trong `AppConfig.VersionSites` (mặc định `uat = https://px-uat.fpt.com`) thì mỗi 20 giây gọi `{site}/api/<endpoint>` theo `VersionMap` (tên repo cuối → endpoint, vd `core-pr = pr-version`, `hrdx-fe = _version`). API trả `0.0.<IID pipeline>+<branch>.<yyMMdd>` (FE: `hrdx-fe/scripts/generate-version.js`); IID ≥ IID pipeline = đã lên (pod mới đã nhận request). Nhãn ở dòng pipeline: ⏳ chờ / ⚠ chưa lên sau 15 phút / ✗ không lên sau 60 phút (tính từ lúc pipeline xong) / ✓ đã lên; báo toast + Zalo (`ZaloWsFor`, workspace chưa nối Auto nào thì Zalo của tab Gerrit đầu tiên có Zalo; chỉ cửa sổ giữ khoá Auto) chỉ khi đang theo dõi trực tiếp, pipeline cũ nạp lại chỉ hiện nhãn. Site sau Kong OIDC (Microsoft) cần cookie phiên: `WebLogin` mở Edge / Chrome có sẵn với profile riêng `Platform.AppData/GitLabMR/weblogin` + cổng debug 127.0.0.1, đọc cookie HttpOnly qua CDP `Storage.getCookies`, lưu mã hoá trong `WebCookies` (theo host). Hết phiên: thử chạy ẩn (`--headless=new`, SSO Microsoft còn nhớ) tối đa 10 phút / lần, không được thì dòng hiện nút 🔑 Đăng nhập (`webLogin`). Trước khi mở, `CloseStaleAsync` đóng trình duyệt cũ còn giữ profile (app tắt / cập nhật giữa lúc đăng nhập ẩn → lần sau "trình duyệt tắt ngay khi mở"). `AppConfig.WebBrowser` = `chrome` để dùng Chrome (profile `weblogin-chrome`); mặc định Edge vì tự đăng nhập bằng tài khoản Windows. Không đọc được cookie Chrome hằng ngày (App-Bound Encryption, Chrome 136+ chặn debug profile mặc định) |
| `Tray.cs`, `TrayIcon.cs` | Khay hệ thống (Win32) |
| `Updater.cs` | Tự cập nhật bằng Velopack (Windows + macOS đều qua feed GitHub Releases) |
| `AppLock.cs`, `DeviceAuth.cs` | Khoá app bằng xác thực máy (Windows Hello / mật khẩu máy; macOS Touch ID qua osascript): `GateAsync` chặn thao tác nhạy cảm trong `OnMessage` (mức 1 luôn hỏi, mức 2 nhớ vài phút), khoá khi mở app / khay / Win+L / idle. Auto vẫn chạy nền khi khoá. Lối thoát: env `GITLABMR_NOLOCK=1` |
| `WsQr.cs` | Nút **QR điện thoại** (⚙ workspace GitLab): `wsQr` → mã QR (QRCoder) chứa `GLMR1:` + base64url(deflate-raw JSON `{v:2, w:[…]}`: **mọi** workspace GitLab đã kết nối, workspace đang mở đứng đầu; mỗi cái có link, token, ★, tick, branch). Mobile vẫn nhận `v:1` (1 workspace) của bản 1.9.43–1.9.45 – cố ý không phải link, chỉ app quét được. Qua khoá app mức 1 (`secrets`); UI tự đóng sau 60 giây |
| `Platform.cs` | `Platform.AppData` (đọc env `APPDATA` khi có `GITLABMR_INSTANCE`, để test cô lập), mã hoá token |

## Quy ước quan trọng
- **Tiếng Việt** trong giao diện, log, commit. Giữ văn phong ngắn gọn.
- `ui.html` là 1 file lớn: sửa xong **luôn** chạy `node --check` trên các `<script>` đã tách ra và mở exe 1 lần – 1 lỗi JS làm trắng cả app (v1.9.11 đã dính). Khi dùng Python sửa file, đọc/ghi `encoding='utf-8'`; script `.ps1` chỉ dùng ASCII.
- Tin nhắn UI → C#: `send('tên', {...})` ↔ `case "tên":` trong `AppHost.OnMessage`; C# → UI: `Send(new { type = "tên", ... })` ↔ handler `H.tên(d)` trong `ui.html`.
- Zalo Bot **không có API tag/mention**; mỗi `sendMessage` trừ hạn mức tháng. Tối đa 3 nơi nhận.
- Panel Pipeline lưu theo tab **GitLab**; tab Gerrit hiện lại các lượt của tab GitLab đã chọn trong Auto.
- Dò repo Gerrit ↔ GitLab: `AutoRunner.MapProject` (cùng đường dẫn, hoặc khác group đầu, hoặc thiếu group đầu); 0 hoặc nhiều repo khớp thì báo lỗi, không đoán.
- Gerrit: Code-Review −2 dính qua các patchset; muốn gỡ phải vote 0. File xlsx tải về qua `Accept: text/plain`.
- Không in token / mật khẩu ra chat hay log; không đọc `NuGet.Config` ra màn hình.

## Build, chạy thử, release
- Build debug: `dotnet build GitLabMR/GitLabMR.csproj -c Debug` (Windows target là `net8.0-windows10.0.19041.0` để gọi WinRT / Windows Hello: exe ở `GitLabMR/bin/Debug/net8.0-windows10.0.19041.0/`; macOS vẫn `net8.0`, code WinRT nằm trong `#if WINDOWS`).
- Bản publish Windows: `.\build.ps1` → `publish\win-x64\GitLabMR.exe` (**không build được khi exe này đang chạy** – nhờ người dùng thoát hẳn app ở khay).
- **Chạy bản thử không đụng dữ liệu thật**: đặt env `APPDATA=<thư mục riêng>`, `WEBVIEW2_USER_DATA_FOLDER`, `GITLABMR_INSTANCE=x`, `WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS=--remote-debugging-port=9333`, copy `config.json` vào `<thư mục riêng>\GitLabMR` và **tắt Auto** (`"Enabled": false`), tắt Zalo / XlsxGuard nếu cần. Điều khiển UI qua CDP (cổng 9333). Chạy exe bằng `run_in_background` (PowerShell tool giết process con khi lệnh kết thúc).
- Chỉ dừng các process nằm trong `bin\Debug`, **không bao giờ** dừng exe `publish\` hay `%LOCALAPPDATA%\GitLabMR\current` của người dùng.
- **Release**: nâng `<Version>` trong `GitLabMR/GitLabMR.csproj`, commit, `git tag vX.Y.Z`, `git push origin main vX.Y.Z`. GitHub Actions (`.github/workflows/build.yml`) **chỉ build khi push tag `v*`** (Windows + Mac chip M, Velopack) rồi tạo Release.
  - Chỉ commit / push / tag khi người dùng bảo. Kiểm tra tag chưa tồn tại: `git ls-remote --tags origin vX.Y.Z` (phiên khác có thể đã dùng).
  - API GitHub từ IP công ty hay bị giới hạn 60 lượt/giờ → xem trạng thái build bằng trình duyệt ở trang Actions.
  - Máy macOS của GitHub hay thiếu, phải chờ lâu. `vpk` bản mac không cho dùng `--bundleId` cùng `--plist`.
  - Máy người dùng không tự cập nhật ngay khi Release vừa lên (cache GitHub): đợi 1–2 phút.

## Bản điện thoại (PWA, thư mục `mobile/`)
- Không sửa `ui.html` / C# cho mobile. `scripts/build-mobile.js` lấy **bản sao** `ui.html`, đổi `window.external` → `window.GLMR`, chèn `mobile/mobile.css` (ẩn tính năng desktop, bố cục điện thoại) + `mobile/backend.js` (thay C# cho tab GitLab, gọi thẳng GitLab API vì GitLab cho CORS ở `/api/v4`; Gerrit thì không nên bỏ) → `publish/mobile/`.
- `backend.js` phải trả đúng các message mà `ui.html` chờ (`init`, `wsList`, `wsInfo`, `connected`, `row`, `done`, `pipeRounds`…). Thêm message mới cho GitLab ở desktop thì thêm `case` tương ứng ở đây, không thì mobile báo "Chỉ có trên bản máy tính".
- Chạy thử: `node scripts/build-mobile.js` rồi mở `publish/mobile` qua `.claude/launch.json` (cấu hình `mobile`, cổng 8787), khung mobile 375×812.
- Riêng mobile (chèn bằng JS trong `backend.js`, không có trong `ui.html`): tab **Repo** ở thanh dưới (đóng mọi panel), nút **Quét QR từ máy tính** trong ⚙ (camera + `mobile/vendor/jsQR.js`, tải khi bấm); mã `GLMR1:` không phải link nên token không vào lịch sử trình duyệt.
- iPhone hay "dính" trang lệch sau khi bật/tắt bàn phím: `mobile.css` khoá `html,body{position:fixed}`, `backend.js` tự `scrollTo(0,0)` khi trang lệch mà không đang gõ. Version mobile hiện cuối ⚙ (`#mVer`, kèm nút Tải bản mới).
- UI mobile riêng (JS trong `backend.js` + `mobile.css`, desktop không đổi): chọn workspace bằng nút `#wsPick` (tên ▾) mở `#wsTabs` thành danh sách dọc; ô CI pipeline chạm = bật/tắt popup job (không mở GitLab, tránh hover/click của desktop), popup thành tấm từ đáy lên, chạm nền để đóng (lớp nổi – danh sách workspace, popup tuỳ chọn, tấm job – đăng ký qua `dismissable()`: chạm ngoài chỉ đóng, nuốt cú click, không tick nhầm repo bên dưới); tab Repo đóng cả ⚙ khi đã kết nối; thanh dưới: icon trên chữ dưới, số đếm là chấm `.mb` ở góc icon (>99 = `99+`); panel Pipeline / Nhật ký / Link là màn riêng (ẩn thanh branch, nút Kiểm tra / Tạo MR, hàng tab trong dock); badge thanh dưới chỉ hiện số; toast ở gần thanh dưới. Rà UI: dựng GitLab giả bằng cách chặn `fetch` tới 1 host giả trong trang thử.
- Mở trên laptop (cuối `mobile.css`): 600–899px = 1 cột 600px giữa màn hình; ≥ 900px = web app: header full ngang (logo `#mBrand`, workspace, ⚙), trái = thanh branch + repo + nút (`clamp(340px,32vw,460px)`), phải = `#dock` là 1 thẻ: hàng tab gạch chân + panel (chữ tiêu đề panel ẩn vì trùng tab); `backend.js` chuyển `.fgrp` (tab Pipeline / Nhật ký / Link kèm số) lên đầu `#dock` khi rộng, về `.foot` khi hẹp; cột phải luôn có 1 panel (bấm lại tab đang mở không đóng), ẩn tab Repo, dòng pipeline 1 hàng như desktop, tấm job CI thành popup góc phải dưới; tối đa 1600px.
- `backend.js` viết lại vài câu chữ desktop của panel Pipeline cho mobile / web: `#pipeFor` ("Áp dụng cho N repo đang tick"), màn trống `.pempty` tiếng Việt; dòng version ghi "điện thoại" / "bản web" theo bề ngang.
- Đưa lên: push `main` có đổi `mobile/**` / `ui.html` → `.github/workflows/pages.yml` deploy GitHub Pages (bật 1 lần: Settings → Pages → Source: GitHub Actions).

## Việc hay gặp
- Thêm tuỳ chọn cho Auto: `AutoFlow` (AppConfig.cs) → `AutoView` + `SaveAuto` (AutoRunner.cs) → checkbox + `renderAuto` + `autoPayload` (ui.html).
- Thêm 1 loại thông báo fail: gọi `AlertAsync(ws, title, text, url, tagAll: true)` nếu cần `@All` (tuỳ chọn `TagAllOnFail`).
- Mọi thay đổi ghi file của người dùng (config, pipelines, auto/*.json) phải đi qua `Platform.AppData` để bản thử không đụng dữ liệu thật.
