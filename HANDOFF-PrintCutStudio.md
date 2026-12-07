# HANDOFF — PrintCutStudio

> **Tên dự án:** `PrintCutStudio`
> **Repository:** `https://github.com/laiminhluc/PrintCutStudio.git` (Private) **[Đã xác minh]**
> **Thư mục gốc cục bộ:** `d:\Vibe Code Project\PrintCutStudio` **[Đã xác minh]**
> **Thời điểm lập bàn giao:** `2026-12-07 17:20 +07:00`

---

## Đọc trước (Quick Start cho OpenAI Codex)

1. **Mục tiêu dự án:** `PrintCutStudio` là phần mềm Windows Desktop độc lập (`C# .NET 8 WPF + SkiaSharp + PDFium`) dành cho xưởng in tem nhãn decal số lượng lớn: nhập file thiết kế (`PNG/JPG/SVG/PDF`) → tự tách đường bế & chuẩn hóa hình học cơ bản → tự xếp khổ giấy & né 4 bon góc → xuất PDF in `1:1` chuẩn màu CMYK/Vector → điều phối gửi lệnh cắt đồng loạt tới hàng chục máy cắt tờ rời camera CCD khác hệ quy chiếu (như **K8 Pro**, **B13 Plus**).
2. **Trạng thái mã nguồn ngay lúc này:** **[Đã xác minh]**
   - Nhánh đang làm: `main` (đồng bộ với `origin/main` tại commit `183d7df` — *"Trước khi làm S line nâng cao"*).
   - Trên working tree hiện có **11 file đã sửa nhưng chưa commit**, chứa trọn vẹn bản nâng cấp **S-Line v3** (*tách tính năng Cắt liên tục S-Line sang Tab 1 `Đường bế`, bổ sung bật/tắt S-Line 2 chiều ngay trong Form `Gửi lệnh cắt` cho cả tờ đã in rời, và thuật toán Bắc cầu vòng Cubic Bézier `≤ 8 mm` + Vòng vô cực `∞∞∞` cho Tròn/Elip/Bo góc/Lục giác/Tam giác kể cả xếp so le tổ ong*).
   - Toàn bộ solution hiện **build sạch `0 Warning(s) / 0 Error(s)`** và **PASS `84/84` bài test xUnit** (chạy xác minh lần cuối lúc `2026-12-07 16:56 +07:00`).
3. **Việc đang dở / Cần làm đầu tiên:**
   - Mở xem `git diff` trên 11 file chưa commit để nắm bản S-Line v3 vừa hoàn tất code + unit test.
   - Chờ chủ dự án chạy kiểm thử giao diện thực tế (hoặc hỗ trợ chỉnh tinh nếu chủ dự án phản hồi sau khi test tay), sau đó commit đợt S-Line v3 này lên `main`.
4. **Quy tắc bắt buộc trước khi sửa bất kỳ dòng code nào:**
   - Đọc kỹ [`AGENTS.md`](AGENTS.md) ở thư mục gốc (*chế độ Ponytail, lazy senior dev mode*: diff ngắn gọn nhất giải quyết trọn vẹn bài toán, không đẻ thêm abstraction/option không ai hỏi, luôn kèm test cho logic mới, và kết thúc câu trả lời bằng 1–2 dòng ghi rõ phần đã bỏ qua/chưa kiểm tra cùng rủi ro người dùng cần biết).
5. **5 nơi cần mở đầu tiên:**
   - [`AGENTS.md`](AGENTS.md) — Quy tắc code bắt buộc của repo.
   - [`src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs`](src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs) & [`src/PrintCutStudio.Core/Services/AutoNestingEngine.cs`](src/PrintCutStudio.Core/Services/AutoNestingEngine.cs) — Lõi xếp khổ, né bon và đường cắt liên tục S-Line v3 đang có thay đổi chưa commit.
   - [`src/PrintCutStudio.Drivers/Transport/MultiCutterDispatchService.cs`](src/PrintCutStudio.Drivers/Transport/MultiCutterDispatchService.cs) & [`src/PrintCutStudio.Drivers/Generation/ProfileCommandGenerator.cs`](src/PrintCutStudio.Drivers/Generation/ProfileCommandGenerator.cs) — Lõi sinh mã máy cắt đa hệ quy chiếu và bắn lệnh song song cho dàn máy.
   - [`src/PrintCutStudio.App/ViewModels/MainViewModel.cs`](src/PrintCutStudio.App/ViewModels/MainViewModel.cs) & [`src/PrintCutStudio.App/MainWindow.xaml`](src/PrintCutStudio.App/MainWindow.xaml) — Điều phối giao diện chính đa Tab.
   - [`src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs`](src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs) & [`src/PrintCutStudio.App/Views/CutOrderPreviewWindow.xaml`](src/PrintCutStudio.App/Views/CutOrderPreviewWindow.xaml) — Trung tâm Gửi lệnh cắt 3 cột (chọn dàn máy + mô phỏng đường dao + hướng đặt giấy).

---

## 1. Mục tiêu và phạm vi

### 1.1. Bài toán giải quyết & Đối tượng sử dụng
- **Đối tượng sử dụng:** **[Do người dùng cung cấp]** Các xưởng in nhanh / gia công tem nhãn decal (từ tiệm có 2 dòng máy khác nhau tới xưởng lớn vận hành **20–50 máy cắt tờ rời** cùng lúc), có thợ thiết kế/bình bài và nhân viên phụ đứng máy cắt.
- **Vấn đề thực tế giải quyết:** **[Do người dùng cung cấp + Đã xác minh trong code]**
  - Một bài tem đã bình và in hàng trăm tờ cần gửi lệnh cắt đồng loạt xuống nhiều dòng máy cắt có **hệ quy chiếu, giao thức lệnh và mã hóa byte khác hẳn nhau** (ví dụ tại xưởng chủ dự án đang chạy máy **K8 Pro** dùng giao thức văn bản `CMD:32` qua TCP port `8080` và máy **B13 Plus** dùng giao thức nhị phân mã hóa `SWFXR` XOR `0x08` qua TCP port `9100`) mà **không phải bình bài lại và không lệch dù chỉ `0.01 mm`**.
  - Cho phép chủ xưởng tự nạp file `.PLT` mẫu từ phần mềm hãng để phần mềm **tự học máy cắt mới** (1 file hoặc hiệu chuẩn từ 2 file hình vuông `50×50 mm` & `100×100 mm` cho máy lạ).
  - Bảo vệ bài đã in bằng **Khóa bố cục có mật khẩu mã hóa** để nhân viên đứng máy cắt chỉ được gửi cắt / xoay hướng đút giấy, không vô tình chạm trượt thông số làm hỏng bản xếp đã in.

### 1.2. Các luồng sử dụng chính **[Đã xác minh]**
1. **Nhập thiết kế & Tạo đường bế (Tab 1 `Đường bế`):** Nhập `PNG`, `JPG`, `SVG`, `PDF` (hỗ trợ PDF nhiều trang, tự trích xuất vector `CutContour` nếu có, hoặc tách nền raster + vector hóa Potrace + khớp 5 hình học cơ bản `Tròn / Elip / Vuông-Chữ nhật bo góc / Tam giác / Lục giác` mượt không răng cưa JPG). Tùy chọn bật **Cắt liên tục S-Line**.
2. **Xếp khổ tự động & Định vị bon (Tab 2 `Xếp khổ`):** Chọn khổ giấy (`A4`, `A3`, `320×420`, `320×480` hoặc tự tạo), chọn 1 trong 3 chế độ xếp (`Khung chữ nhật`, `Tiết kiệm giấy` lồng khít/so le tổ ong, `Kẻ ô cắt thẳng`), tự khoét né riêng 4 góc có bon (`4 chấm tròn Ø5mm` hoặc `4 bon chữ L`) mà không xóa mất cả hàng/cột.
3. **Xuất file PDF đem in (`Xuất PDF in 1:1`):** Xuất PDF chuẩn kích thước vật lý `1:1` kèm 4 bon đen tuyền `100% K` (`PDF 1.4`, `PDF/X-1a:2001` phẳng hóa ICC CMYK, hoặc `PDF/X-4` giữ nguyên 100% vector gốc qua PDFium Form XObject). Tự động bật khóa bố cục sau khi xuất PDF (nếu bật trong cài đặt mật khẩu).
4. **Lưu / Mở thư viện dự án (`.pcs`) & Đa Tab:** Làm việc nhiều bài song song trên thanh Tab, lưu gói `.pcs` tự chứa toàn bộ ảnh/PDF gốc + vị trí tem + đường cắt đóng băng `0.00 mm` + trạng thái khóa mật khẩu.
5. **Điều phối dàn máy & Gửi lệnh cắt (`Gửi lệnh cắt...`):** Mở Trung tâm Gửi lệnh cắt 3 cột → lọc/chọn 1 máy hoặc cả dàn hàng chục máy → xem mô phỏng đường dao & hình chụp hướng đặt tờ in theo đúng hệ quy chiếu từng máy → xoay nhanh lệnh cắt `0° / 90° / 180° / 270°` hoặc bật/tắt S-Line ngay tại chỗ → mã hóa độc lập theo từng `MachineProfile` và gửi song song qua LAN/COM/USB.

### 1.3. Quy tắc nghiệp vụ bất biến & Tiêu chí nghiệm thu đã thống nhất **[Đã xác minh + Do người dùng cung cấp]**
- **Độ chính xác tọa độ `0.00 mm` (Paper-First Architecture):** Khổ giấy, lề in (`PrintMargin*`, mặc định `5 mm`), lề tâm bon (`Margin*`, mặc định `10 mm`) và tọa độ tem thuộc về **Tờ giấy / Bài cắt**, hoàn toàn độc lập với máy cắt. Đổi máy cắt, xoay hướng nạp giấy lúc cắt (`0°/90°/180°/270°`), hay bật/tắt S-Line **tuyệt đối không làm xê dịch vị trí bất kỳ con tem nào trên bản in**.
- **Giao diện chính không có ô chọn máy cắt:** **[Do người dùng cung cấp]** Thanh công cụ chính chỉ phục vụ thiết kế – xếp khổ – xuất PDF; toàn bộ việc chọn máy, quản lý máy, nhân bản dải IP và gửi hàng loạt nằm tại cửa sổ `Trung tâm Gửi lệnh cắt` (`CutOrderPreviewWindow`) và `Menu → Máy cắt / Công cụ`.
- **Chuẩn nạp giấy khay trên `Rotate90CW` (xoay `270° CCW`):** **[Đã xác minh]** Với tờ khổ dọc (`HeightMm > WidthMm`, vd `320×420 mm`) trên K8 Pro và B13 Plus, lệnh cắt tự xoay `Rotate90CW` không lật gương (`det = +1`) để **mép DƯỚI của bản thiết kế đi vào máy trước**, góc **Dưới-Phải là Home `(X=0, Y=0)`**.
- **Quy tắc S-Line v3:** **[Do người dùng cung cấp]**
  - Mặc định tắt, người dùng chủ động bật ở Tab `Đường bế` hoặc bật/tắt trực tiếp trong Form `Gửi lệnh cắt` (kể cả sau khi tờ decal đã in với đường bế rời).
  - Hình vuông / chữ nhật góc vuông: nối toàn bộ thành **2 nét S-Line ngang & dọc liên tục** có đoạn cua vuông góc ngoài lề lố rìa mặc định **`1.5 mm`**, tự ngắt nhấc dao an toàn khi gặp vùng 4 bon hoặc khớp chữ T nội bộ.
  - Hình học cơ bản khác (`Tròn`, `Elip`, `Bo góc`, `Lục giác`, `Tam giác`, kể cả xếp so le tổ ong hoặc cách nhau `≤ 8.0 mm`): bắc cầu cong chữ S mượt (Cubic Bézier, không gãy góc `90°`) qua phần decal thừa và khép liền lượt đi + lượt về thành **1 vòng vô cực `∞∞∞` đứt đủ 100% chu vi** cho mỗi dãy. Cách xa `> 8.0 mm` tự nhấc dao; hình tự do (`Freeform`) luôn giữ cắt vòng kín truyền thống.
  - Mọi đường cắt trên Canvas vẽ **cùng 1 màu đang chọn** (không tô tách 2 màu Đỏ/Xanh cho S-Line để dành quy ước Đỏ/Xanh cho máy 2 trụ dao Cấn + Cắt trong tương lai).
- **Tiêu chí kỹ thuật khi build:** `dotnet build PrintCutStudio.sln` đạt **`0 Warning(s) / 0 Error(s)`** và `dotnet test` PASS 100%.

### 1.4. Các đề xuất / tính năng tương lai đang tạm hoãn chờ chủ dự án quyết định mở
1. ** Tối ưu đường chạy dao nâng cao (DP Viterbi chọn điểm hạ dao toàn cục + `2-Opt` gỡ đường chéo):** Đã ghi thiết kế tại [`docs/ROADMAP_TOOLPATH_OPTIMIZATION.md`](docs/ROADMAP_TOOLPATH_OPTIMIZATION.md) — chủ dự án yêu cầu lưu file để làm ở giai đoạn tối ưu sau. **[Do người dùng cung cấp]**
2. **Cầu nối HTTP cục bộ với CorelDRAW / Illustrator / Affinity 3.3+:** Đã ghi thiết kế tại [`docs/ROADMAP_DESIGN_APP_BRIDGE.md`](docs/ROADMAP_DESIGN_APP_BRIDGE.md) — tạm hoãn để ưu tiên hoàn thiện bản độc lập trước. **[Do người dùng cung cấp]**
3. **Hỗ trợ máy cắt 2 trụ dao (1 dao Cấn + 1 dao Cắt phân biệt bằng 2 màu Đỏ / Xanh):** Mới được chủ dự án nhắc tới làm định hướng tương lai khi yêu cầu giữ 1 màu thống nhất cho đường cắt hiện tại; **chưa có kế hoạch chi tiết**. **[Do người dùng cung cấp]**

---

## 2. Repo và trạng thái mã nguồn

### 2.1. Thông tin Git đã xác minh trực tiếp **[Đã xác minh]**
- **Remote URL (`origin`):** `https://github.com/laiminhluc/PrintCutStudio.git`
- **Thư mục gốc:** `d:\Vibe Code Project\PrintCutStudio`
- **Nhánh hiện tại:** `main` (tracking `origin/main`, không lệch commit so với remote: `HEAD == origin/main == 183d7df`).
- **Lịch sử toàn bộ các commit trong repo (`git log --oneline --decorate`):**
  - `183d7df` (`HEAD -> main, origin/main`) — `Trước khi làm S line nâng cao` *(đã bao gồm Hệ thống điều phối gửi lệnh cắt đa máy 3 cột, Nhóm máy, Khổ cắt tối đa 2 chiều, Nhân bản máy tự tăng IP, dọn bỏ chọn máy khỏi Toolbar chính, ô màu đường cắt thứ 7 `#2563EB`, và S-Line v2)*.
  - `15bce2f` (`tag: v1.2.0`) — `v1.2.0: Xoay ban cat 4 goc + Huong dan dat giay & Khoa tai lieu theo Tab co mat khau`.
  - `a4c8df1` (`tag: v1.1.0`) — `v1.1.0: Dong goi Profile mau (K8 Pro, B13 Plus), luu cau hinh AppData & khoi phuc may mau`.
  - `4f41824` — `Initial commit: PrintCutStudio`.
- **PR / Issue trên GitHub:** **[Còn thiếu / Chưa xác minh]** Không có quyền/CLI truy cập GitHub API trong phiên local để kiểm tra danh sách Issue/PR trên web; mọi phát triển từ commit đầu tiên tới nay đều đi trực tiếp trên nhánh `main`.

### 2.2. Công việc chưa commit trên máy cục bộ (11 file Modified — S-Line v3) **[Đã xác minh]**
Kết quả `git status --short` hiện có đúng **11 file `M` (Modified)** thuộc đợt nâng cấp **S-Line v3** (chưa có file untracked nào ngoài `HANDOFF-PrintCutStudio.md` mới tạo này):

1. [`src/PrintCutStudio.Core/Models/PrintCutModels.cs`](src/PrintCutStudio.Core/Models/PrintCutModels.cs) — Thêm `EnableSLineCut`, `SLineExtendMm` vào `NestingOptions`; thêm `IsSLineEnabled` vào `NestedSheet`.
2. [`src/PrintCutStudio.Core/Models/ProjectFileModels.cs`](src/PrintCutStudio.Core/Models/ProjectFileModels.cs) — Lưu `EnableSLineCut` và `SLineExtendMm` trong `ProjectDocument` (`.pcs`).
3. [`src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs`](src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs) — Nâng cấp lên S-Line v3: nhận diện thêm `Hexagon` & `Triangle` (cả qua metadata lẫn polygon trực tiếp), tự chọn trục chuỗi (`Horizontal` vs `Vertical` cho bố cục so le tổ ong), bắc cầu cong Cubic Bézier cho khe hở `≤ 8.0 mm` có kiểm tra va chạm 3 lớp, và gộp Sóng đi + Sóng về thành 1 vòng khép kín `∞∞∞` cho mỗi dãy.
4. [`src/PrintCutStudio.Core/Services/AutoNestingEngine.cs`](src/PrintCutStudio.Core/Services/AutoNestingEngine.cs) — Gỡ bỏ việc ép khung cắt làm xê dịch vị trí ảnh; thêm `RebuildSheetSLinePaths` và `BuildTransientSLineCutJob` để bật/tắt S-Line tức thì (`< 5 ms`) trên tờ đã xếp sẵn với sai lệch vị trí `0.00 mm`.
5. [`src/PrintCutStudio.Drivers/Projects/ProjectArchiveService.cs`](src/PrintCutStudio.Drivers/Projects/ProjectArchiveService.cs) — Lưu `EnableSLineCut`, `SLineExtendMm` vào `.pcs` và gắn hậu tố `" · S-Line"` trên nhãn thẻ `Bài đã lưu`.
6. [`src/PrintCutStudio.App/Models/WorkspaceDocumentTab.cs`](src/PrintCutStudio.App/Models/WorkspaceDocumentTab.cs) — Lưu trạng thái `EnableSLineCut` & `SLineExtendMm` riêng theo từng Tab tài liệu và khi `CloneAsNewTab`.
7. [`src/PrintCutStudio.App/ViewModels/MainViewModel.cs`](src/PrintCutStudio.App/ViewModels/MainViewModel.cs) — Đưa `EnableSLineCut` & `SLineExtendMm` về Tab 1 `Đường bế` (`RefreshExistingSheetsSLineInPlace` không chạy lại xếp khổ), trả Tab 2 về 3 chế độ xếp khổ thuần, tự nâng cấp mượt các file `.pcs` cũ lưu ở `NestingMode.SLineContinuous`.
8. [`src/PrintCutStudio.App/MainWindow.xaml`](src/PrintCutStudio.App/MainWindow.xaml) — Thêm card `Đường cắt liên tục S-Line` + dòng lưu ý `Khoảng cách = 0 mm` vào Tab 1 `Đường bế`; gỡ radio button S-Line khỏi Tab 2 `Xếp khổ`.
9. [`src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs`](src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs) — Nâng cấp thành công tắc 2 chiều `UseSLineOrSharedForThisCut` cho phép **bật mới** S-Line ngay lúc gửi cắt trên tờ đã in bế rời (hoặc đã khóa) cũng như tắt về vòng kín thường.
10. [`src/PrintCutStudio.App/Views/CutOrderPreviewWindow.xaml`](src/PrintCutStudio.App/Views/CutOrderPreviewWindow.xaml) — Hiển thị cố định thanh bật/tắt S-Line 2 chiều cho mọi tờ cắt có tem.
11. [`tests/PrintCutStudio.Tests/Phase2PrintCutEngineTests.cs`](tests/PrintCutStudio.Tests/Phase2PrintCutEngineTests.cs) — Cập nhật và bổ sung các bài test xUnit cho vòng vô cực `∞∞∞`, cầu vòng khe hở `3 mm`, tự ngắt khi `> 8 mm`, tròn xếp so le tổ ong, lục giác, tam giác lồng `▲▼▲▼`, và bật S-Line sau khi in với độ lệch `0.000000 mm`.

### 2.3. Điểm khác biệt giữa tài liệu/lịch sử cũ và trạng thái Repo thực tế **[Đã xác minh]**
- **Điểm khác biệt 1 (`docs/ROADMAP_LAYOUT_LOCK.md` vs Code thực tế):** Dòng đầu của [`docs/ROADMAP_LAYOUT_LOCK.md`](docs/ROADMAP_LAYOUT_LOCK.md) vẫn ghi *"Trạng thái: Ghi nhận sẵn sàng triển khai — tạm dừng theo yêu cầu"*, **NHƯNG trên thực tế tính năng này ĐÃ ĐƯỢC TRIỂN KHAI ĐẦY ĐỦ VÀ NÂNG CẤP THÊM MẬT KHẨU PBKDF2-SHA256** từ commit `15bce2f` (`v1.2.0`) trong [`SecuritySettingsRepository.cs`](src/PrintCutStudio.Core/Services/SecuritySettingsRepository.cs), [`LockPasswordSettingsWindow.xaml`](src/PrintCutStudio.App/Views/LockPasswordSettingsWindow.xaml), [`UnlockPasswordPromptWindow.xaml`](src/PrintCutStudio.App/Views/UnlockPasswordPromptWindow.xaml), và [`MainViewModel.cs`](src/PrintCutStudio.App/ViewModels/MainViewModel.cs). Không cần làm lại tính năng này.
- **Điểm khác biệt 2 (S-Line v1/v2 trong commit `183d7df` vs S-Line v3 trong working tree):** Trong commit `183d7df`, S-Line vẫn đang nằm ở Tab 2 `Xếp khổ` như chế độ thứ 4 (`NestingMode.SLineContinuous`) và chỉ nối hình tròn khi chạm sát `0 mm` bằng 2 nét sóng hở. Trong **11 file chưa commit trên đĩa**, S-Line đã được chuyển sang Tab 1 `Đường bế` theo kiến trúc v3 mới nhất của chủ dự án (giữ lại giá trị enum `NestingMode.SLineContinuous` trong `PrintCutModels.cs` chỉ để đọc tương thích ngược file `.pcs` cũ).

---

## 3. Cách cài đặt, chạy và kiểm tra

### 3.1. Môi trường & Công cụ trên máy này **[Đã xác minh]**
- **Hệ điều hành:** Windows (`win-x64`), Shell mặc định: **Windows PowerShell 5.1** *(Lưu ý: PowerShell 5.1 không hỗ trợ toán tử `&&` hay `||`; dùng `; if ($LASTEXITCODE -eq 0) { ... }`)*.
- **.NET SDK đang cài đặt:** `10.0.404` (`dotnet --version`). Các project target `net8.0` (`PrintCutStudio.Core`) và `net8.0-windows` (`Drivers`, `App`, `Tests`) kèm `<RollForward>Major</RollForward>` nên build và chạy trực tiếp trên SDK `10.0.404` không cần cài thêm runtime khác.
- **Lưu ý đặc biệt về lệnh `git` trên máy này:** **[Đã xác minh]** `git` không nằm sẵn trong biến `PATH` mặc định của PowerShell non-interactive; binary Git nằm tại bản đi kèm GitHub Desktop:
  ```powershell
  $git = "C:\Users\laimi\AppData\Local\GitHubDesktop\app-3.7.2\resources\app\git\cmd\git.exe"
  & $git status
  ```
  *(Ngoài ra `git push` từ terminal headless có thể treo chờ cửa sổ xác thực tương tác; thường chỉ cần commit/tag local rồi nhắc chủ dự án bấm `Push origin` trên GitHub Desktop).*
- **Thư viện NuGet chính (tự nạp qua `dotnet restore`):**
  - `Clipper2` (`1.4.0`) — Bù lề đa giác (offset/inward/outward) & xử lý hình học.
  - `SkiaSharp` / `SkiaSharp.Views.WPF` (`2.88.9`) — Dựng Canvas 60 FPS, xử lý ảnh, ICC/raster PDF.
  - `Svg.Skia` (`2.0.0.4`) — Đọc và dựng vector SVG.
  - `PDFtoImage` (`4.0.1`) — Kéo theo thư viện gốc Chromium **`pdfium.dll`** (được tái sử dụng qua P/Invoke trong `PdfiumImpositionComposer.cs` để bình trang PDF vector `0%` rasterization!).
  - `System.IO.Ports` (`8.0.0`) — Giao tiếp máy cắt qua cổng Serial / USB-COM.
  - `CommunityToolkit.Mvvm` (`8.3.2`) — Source generator MVVM (`[ObservableProperty]`, `[RelayCommand]`).
  - `xunit` (`2.9.2`) + `Microsoft.NET.Test.Sdk` (`17.11.1`).

### 3.2. Các lệnh Build, Chạy App và Chạy Kiểm thử **[Đã xác minh]**
Chạy tất cả các lệnh sau tại thư mục gốc `d:\Vibe Code Project\PrintCutStudio`:

1. **Kiểm tra xem ứng dụng có đang được người dùng mở hay không (BẮT BUỘC kiểm tra trước khi `dotnet build`):**
   - Nếu `PrintCutStudio.App.exe` đang mở, MSBuild sẽ báo lỗi khóa file `MSB3027`. Không tự ý tắt tiến trình của người dùng khi chưa hỏi.
   ```powershell
   Get-Process -Name "PrintCutStudio.App","PrintCutStudio" -ErrorAction SilentlyContinue
   ```
2. **Khôi phục gói & Biên dịch toàn bộ Solution:**
   ```powershell
   dotnet build .\PrintCutStudio.sln
   ```
3. **Chạy toàn bộ 84 bài kiểm thử tự động (xUnit):**
   ```powershell
   dotnet test .\PrintCutStudio.sln --no-build
   ```
4. **Khởi chạy ứng dụng Desktop WPF:**
   ```powershell
   dotnet run --project .\src\PrintCutStudio.App\PrintCutStudio.App.csproj
   ```
5. **(Tùy chọn) Cập nhật đồ thị mã nguồn Graphify cục bộ sau khi sửa code:**
   - Thư mục `graphify-out/` đang có sẵn trên máy cục bộ (đã loại khỏi Git trong `.gitignore`).
   ```powershell
   graphify update .
   ```

### 3.3. Biến môi trường, Cấu hình cục bộ & Điều kiện kiểm thử phần cứng **[Đã xác minh]**
- **Biến môi trường:** Ứng dụng `PrintCutStudio` **không sử dụng bất kỳ biến môi trường, API key hay dịch vụ đám mây nào** (chạy offline 100% tại xưởng).
- **Dữ liệu cấu hình người dùng lưu ngoài repo (tự khởi tạo lần đầu chạy app qua [`AppDataPaths.cs`](src/PrintCutStudio.Core/Services/AppDataPaths.cs)):**
  - `%AppData%\PrintCutStudio\Profiles\*.json` — Danh sách cấu hình các máy cắt của xưởng (lần đầu mở tự chép từ `DefaultProfiles\K8 Pro.json` và `B13 Plus.json` với IP mẫu trung tính `192.168.1.100`).
  - `%AppData%\PrintCutStudio\PaperPresets.json` — Khổ giấy mặc định & các khổ tùy chỉnh.
  - `%AppData%\PrintCutStudio\CutOrderSettings.json` — Tùy chọn thuật toán thứ tự cắt & danh sách tên dàn máy tích chọn lần gần nhất (`LastSelectedProfileNames`).
  - `%AppData%\PrintCutStudio\PdfExportSettings.json` — Cấu hình chuẩn PDF/DPI/hệ màu lần xuất gần nhất.
  - `%AppData%\PrintCutStudio\SecuritySettings.json` — Salt + Hash PBKDF2-HMAC-SHA256 (`100,000` vòng) của mật khẩu mở khóa bài cắt (nếu chủ xưởng đã đặt). **Tuyệt đối không đọc/in nội dung file này vào tài liệu hay log.**
  - `Documents\PrintCutStudio\Projects\*.pcs` — Thư viện lưu các file dự án `.pcs` (có thể đổi thư mục qua `ProjectLibrarySettings.json`).
- **Kiểm thử khi không kết nối máy cắt vật lý:**
  - Có thể kiểm thử đầy đủ 100% luồng nhập ảnh/PDF, tạo bế, S-Line, xếp khổ, xuất PDF in `1:1`, khóa mật khẩu, mô phỏng thứ tự cắt trên `CutOrderPreviewWindow` và bấm nút **`Lưu .PLT...`** để kiểm tra nội dung byte lệnh xuất ra đĩa.
  - Bộ test tích hợp [`TcpLoopbackIntegrationTests.cs`](tests/PrintCutStudio.Tests/TcpLoopbackIntegrationTests.cs) và mock transport trong [`Phase2PrintCutEngineTests.cs`](tests/PrintCutStudio.Tests/Phase2PrintCutEngineTests.cs) cho phép kiểm thử toàn bộ luồng truyền TCP & điều phối đa máy trên `127.0.0.1` mà không cần máy cắt thật.

---

## 4. Sơ đồ mã nguồn và luồng xử lý

### 4.1. Cấu trúc thư mục Solution **[Đã xác minh]**
```text
d:\Vibe Code Project\PrintCutStudio\
├── AGENTS.md                                  # Quy tắc lập trình bắt buộc (Ponytail lazy senior dev mode)
├── PrintCutStudio.sln                         # Solution .NET 8 (4 projects)
├── docs/
│   ├── ROADMAP_DESIGN_APP_BRIDGE.md           # Thiết kế cầu nối Corel/Illustrator/Affinity (tương lai)
│   ├── ROADMAP_LAYOUT_LOCK.md                 # Tài liệu thiết kế ban đầu của Khóa bố cục (đã code xong ở v1.2.0)
│   └── ROADMAP_TOOLPATH_OPTIMIZATION.md       # Thiết kế tối ưu DP Viterbi + 2-Opt (tương lai)
├── src/
│   ├── PrintCutStudio.Core/                   # Thuần thuật toán hình học & Model (net8.0, không phụ thuộc WPF/Skia)
│   │   ├── Models/                            # PrintCutModels, GeometryModels, CutOrderOptions, PdfExportOptions, ProjectFileModels
│   │   └── Services/                          # AutoContourEngine, PotraceVectorizer, PrimitiveShapeFitter, AutoNestingEngine,
│   │                                          # SLineCutPathBuilder, CutPathOptimizer, OvercutProcessor, SecuritySettingsRepository,
│   │                                          # PaperPresetRepository, CutOrderSettingsRepository, PdfExportSettingsRepository, AppDataPaths
│   ├── PrintCutStudio.Drivers/                # Xuất PDF nhà in, Mã hóa lệnh máy cắt, Học .PLT, Lưu .pcs & Giao tiếp phần cứng
│   │   ├── Export/                            # PrintPdfExporter, PdfiumImpositionComposer, NativePdfWriter, IccColorConverter
│   │   ├── Generation/                        # ProfileCommandGenerator, HardcodedPltGenerator
│   │   ├── Models/                            # MachineProfile (cấu hình JSON từng máy cắt)
│   │   ├── Profiles/                          # PltProfileAnalyzer (1 file), TwoFilePltCalibrator (2 file), ProfileRepository
│   │   ├── Projects/                          # ProjectArchiveService (đóng gói/giải nén ZIP .pcs)
│   │   ├── Transport/                         # MultiCutterDispatchService, TcpCutterTransport, SerialCutterTransport, WindowsRawPrinterTransport
│   │   └── Utilities/                         # GenericByteCipher, SwfxrCipher (mã hóa B13 Plus), HexFormatter
│   └── PrintCutStudio.App/                    # Giao diện người dùng WPF + SkiaSharp Canvas (net8.0-windows)
│       ├── App.xaml(.cs)                      # Điểm khởi chạy ứng dụng (StartupUri="MainWindow.xaml")
│       ├── MainWindow.xaml(.cs)               # Cửa sổ làm việc chính 3 cột + thanh Đa Tab + thanh đổi màu đường cắt
│       ├── DefaultProfiles/                   # K8 Pro.json, B13 Plus.json (mẫu đi kèm bộ cài)
│       ├── Controls/                          # SkiaCanvasControl (vẽ tờ giấy/tem/bon/bế 60FPS), NumericUpDownControl, InputBehaviors
│       ├── Models/                            # WorkspaceDocumentTab, UiModels, SavedProjectItem
│       ├── Services/                          # DesignImportService (đọc PNG/JPG/SVG/PDF + trích xuất vector PDF), ThemeManager
│       ├── Themes/                            # DarkTheme.xaml, LightTheme.xaml, ControlStyles.xaml
│       ├── ViewModels/                        # MainViewModel, CutOrderPreviewViewModel, ProfileManagerViewModel,
│       │                                      # ImportProfileFromPltViewModel, PaperPresetManagerViewModel, ExportPdfViewModel
│       └── Views/                             # CutOrderPreviewWindow, ProfileManagerWindow, ImportProfileFromPltWindow,
│                                              # PaperPresetManagerWindow, ExportPdfDialog, CutterToolsWindow,
│                                              # LockPasswordSettingsWindow, UnlockPasswordPromptWindow
└── tests/
    └── PrintCutStudio.Tests/                  # 84 bài test xUnit bảo vệ toàn bộ thuật toán & giao thức máy cắt
```

### 4.2. Chi tiết các luồng xử lý chính **[Đã xác minh]**

1. **Luồng 1 — Nhập file thiết kế & Tạo đường bế chuẩn hóa:**
   - **Điểm vào:** `MainViewModel.ImportDesignFiles` → [`DesignImportService.ImportFile`](src/PrintCutStudio.App/Services/DesignImportService.cs).
   - **Xử lý:**
     - Với `PDF` / `SVG`: ưu tiên tách đường vector màu pha `CutContour` (nếu có); nếu không có thì render mặt nạ độ phân giải cao để dò viền ngoài nhưng vẫn giữ nguyên `OriginalPdfBytes` / `SKPicture` gốc để khi xuất PDF in không bị vỡ hạt.
     - Với ảnh `PNG` / `JPG` hoặc mặt nạ: gọi [`AutoContourEngine`](src/PrintCutStudio.Core/Services/AutoContourEngine.cs) → [`PotraceVectorizer`](src/PrintCutStudio.Core/Services/PotraceVectorizer.cs) → [`PrimitiveShapeFitter.TryFitAndReplace`](src/PrintCutStudio.Core/Services/PrimitiveShapeFitter.cs) (tự nhận diện và thay răng cưa ảnh bằng đường cong Bézier giải tích mượt cho `Tròn`, `Elip`, `Chữ nhật / Bo góc`, `Tam giác`, `Lục giác`; đồng thời tạo `OpaquePixelMask` dùng để né bon chính xác tới từng điểm ảnh mực).
   - **Đầu ra:** `DesignPackage` (`StickerDesign` với `CutContoursMm` hệ tọa độ gốc Trái-Dưới `mm` + `ArtworkRenderAsset`).

2. **Luồng 2 — Xếp khổ tự động & Khoét né 4 bon góc:**
   - **Điểm vào:** `MainViewModel.RunAutoNestingCore` (chạy bất đồng bộ có `CancellationToken` riêng cho từng Tab `WorkspaceDocumentTab.NestingCts`) → [`AutoNestingEngine.Nest`](src/PrintCutStudio.Core/Services/AutoNestingEngine.cs).
   - **Xử lý:** Xếp theo `RectangularMaxRects`, `TrueShapeSaving` (lưới bitboard 64-bit + lát gạch lồng khít/so le tổ ong ngang & dọc), hoặc `GridSharedCut`; căn giữa khối tem vào vùng in `[PrintMarginLeft .. Width - PrintMarginRight]` (`CenterAllSheetsInPrintArea`); kiểm tra va chạm điểm ảnh mực với 4 vùng `MarkKeepOutShape` (`OpaquePixelsOverlapMark`).
   - **Đầu ra:** `NestingResult` gồm danh sách `NestedSheet` (mỗi tờ chứa `Placements` với `ArtworkXMm/YMm` tính theo gốc vùng cắt `(MarginLeftMm, MarginBottomMm)`).

3. **Luồng 3 — Nối đường cắt liên tục S-Line v3 (Độc lập xếp khổ):**
   - **Điểm vào:**
     - Lúc xếp khổ (nếu `options.EnableSLineCut == true`): cuối hàm `AutoNestingEngine.Nest`.
     - Khi người dùng tick/bỏ tick `Cắt liên tục S-Line` ở Tab 1 `Đường bế`: `MainViewModel.RefreshExistingSheetsSLineInPlace` → `AutoNestingEngine.RebuildSheetSLinePaths`.
     - Khi người dùng tick/bỏ tick `⚡ Cắt liên tục S-Line cho lần cắt này` trong Form `Gửi lệnh cắt`: `CutOrderPreviewViewModel.BuildEffectiveCutJob` → `AutoNestingEngine.BuildTransientSLineCutJob`.
   - **Xử lý:** [`SLineCutPathBuilder.Build`](src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs) tách riêng mọi lỗ rỗng trong tem để cắt trước → gom tem vuông/chữ nhật góc vuông vào `BuildSharpSerpentineSLinePathsForSubset` (2 đường S-Line ngang & dọc cua ngoài lề `+1.5 mm`) → gom `Tròn/Elip/Bo góc/Lục giác/Tam giác` vào `BuildAdaptiveInfinityLoops` (tự chọn trục Ngang/Dọc, bắc cầu cong Cubic Bézier cho khe `≤ 8 mm` có kiểm tra va chạm 3 lớp, khép thành 1 vòng `∞∞∞` mỗi dãy) → giữ nguyên vòng kín cho `Freeform`.
   - **Đầu ra:** `sheet.SharedCutPathsMm` (hoặc `CutJob` tạm thời lúc gửi cắt) với **0.00 mm xê dịch vị trí tem**.

4. **Luồng 4 — Xuất file PDF in `1:1` chuẩn nhà in:**
   - **Điểm vào:** `MainViewModel.ExportPrintPdfAsync` → [`PrintPdfExporter.ExportSheetsToPdf`](src/PrintCutStudio.Drivers/Export/PrintPdfExporter.cs).
   - **Xử lý:**
     - Nếu bài có nguồn vector (`PDF`/`SVG`) và chọn `PDF 1.4` hoặc `PDF/X-4`: chạy [`PdfiumImpositionComposer.TryWriteVectorImposedPdf`](src/PrintCutStudio.Drivers/Export/PdfiumImpositionComposer.cs) thông qua P/Invoke `pdfium.dll` (`FPDF_NewXObjectFromPage` + `FPDFPageObj_Transform`) để bình trang vector nguyên bản `0%` rasterization, sau đó nối bản cập nhật tăng dần ISO 32000-1 vẽ 4 bon vector `100% K` và màu Spot `/CutContour`.
     - Nếu toàn ảnh raster hoặc chọn `PDF/X-1a:2001`: chạy [`NativePdfWriter.WriteRasterDocument`](src/PrintCutStudio.Drivers/Export/NativePdfWriter.cs) kèm [`IccColorConverter`](src/PrintCutStudio.Drivers/Export/IccColorConverter.cs).
   - **Hậu xử lý bảo vệ:** Nếu `SecuritySettings.AutoLockAfterPdfExport == true` và đã cài mật khẩu, tự động khóa cứng Tab vừa xuất PDF để bảo vệ bản in.

5. **Luồng 5 — Học máy cắt từ `.PLT` & Nhân bản dàn máy:**
   - **Điểm vào:** [`ImportProfileFromPltViewModel`](src/PrintCutStudio.App/ViewModels/ImportProfileFromPltViewModel.cs) / [`ProfileManagerViewModel`](src/PrintCutStudio.App/ViewModels/ProfileManagerViewModel.cs).
   - **Xử lý:** [`PltProfileAnalyzer.AnalyzeFile`](src/PrintCutStudio.Drivers/Profiles/PltProfileAnalyzer.cs) tự giải mã cả văn bản thường lẫn nhị phân XOR (`SWFXR` của B13 Plus), trích xuất `HeaderTemplate`, `PenUpCmd`, `PenDownCmd`, `UnitsPerMm`, `PortraitFeedMode`; nếu máy lạ không ghi khổ giấy trong header thì kích hoạt [`TwoFilePltCalibrator.CalibrateFiles`](src/PrintCutStudio.Drivers/Profiles/TwoFilePltCalibrator.cs). Nút `⧉ Nhân bản máy` gọi `MachineProfile.CreateIncrementedClone` tự tăng số thứ tự tên máy và số đuôi IPv4 +1.
   - **Đầu ra:** File JSON lưu tại `%AppData%\PrintCutStudio\Profiles\<TenMay>.json`.

6. **Luồng 6 — Mô phỏng, Xoay bản cắt 4 góc & Điều phối gửi song song đa máy:**
   - **Điểm vào:** Nút `Gửi lệnh cắt...` → `MainViewModel.OpenCutDispatchCenter` → [`CutOrderPreviewWindow`](src/PrintCutStudio.App/Views/CutOrderPreviewWindow.xaml).
   - **Xử lý:**
     - Cột Giữa & Phải chiếu trực tiếp theo máy đang click xem (`PreviewMachine`): gọi `ProfileCommandGenerator.PrepareMachineSpacePreview` → `TransformJobForMachineFeed` (nhóm xoay cứng $C_4$, `det = +1`) → [`CutPathOptimizer.Optimize`](src/PrintCutStudio.Core/Services/CutPathOptimizer.cs) (`ReduceFeed`, `StripMode`, `ReduceTravel`, `None`, cắt lặp `1×/2×/3×`).
     - Khi bấm gửi đồng loạt: [`MultiCutterDispatchService.DispatchBatchAsync`](src/PrintCutStudio.Drivers/Transport/MultiCutterDispatchService.cs) chặn trùng `IP:Port`/`COM`, lọc máy thiếu bon / cảnh báo vượt khổ 2 chiều (`MaxCarriageWidthMm` × `MaxFeedLengthMm`), **sinh payload độc lập theo từng `MachineProfile`**, bắn song song tối đa `8` kết nối LAN (`SemaphoreSlim(8)`), báo kết quả từng dòng và cho phép bấm **`↻ Gửi lại N máy lỗi`** chỉ bắn lại đúng các máy rớt mạng.

---

## 5. Tiến độ thực tế

### 5.1. Phần đã hoàn thành, đã kiểm tra và đã commit trong Repo (`HEAD = 183d7df`) **[Đã xác minh]**
1. **Tự động tách đường bế + Chuẩn hóa 5 hình cơ bản + Nhập PDF/SVG vector + Né 4 bon góc theo điểm ảnh mực** *(đã có unit test trong `Phase2PrintCutEngineTests.cs`)*.
2. **Kiến trúc Đa Tab tài liệu (`WorkspaceDocumentTab`), chỉ báo chưa lưu `*`, nhân bản tab, lưu gói dự án tự chứa `.pcs`** *(đã commit ở `a4c8df1` & `15bce2f`, có test round-trip `.pcs`)*.
3. **Đóng gói `DefaultProfiles\` (`K8 Pro.json`, `B13 Plus.json`), lưu cấu hình `%AppData%\PrintCutStudio\`, nút `↺ Khôi phục máy mẫu`** *(commit `a4c8df1` / `v1.1.0`)*.
4. **Xoay hướng nạp giấy tức thời 4 góc (`0° / 90° / 180° / 270°`) + Khung hướng dẫn đặt bản in độ nét cao (`2200 px`) chiếm 40% chiều ngang cửa sổ** *(commit `15bce2f` / `v1.2.0`)*.
5. **Khóa bố cục sản xuất theo từng Tab (`Ctrl+L`) + Mật khẩu bảo vệ `PBKDF2-HMAC-SHA256` (`6–16` ký tự) + Tự khóa sau khi xuất PDF** *(commit `15bce2f` / `v1.2.0`)*.
6. **Hệ thống Điều phối gửi lệnh cắt hàng loạt đa máy 3 cột (`MultiCutterDispatchService`) + Phân nhóm dàn máy + Khổ cắt tối đa 2 chiều do khách đặt + Nhân bản máy tự tăng IP + Dọn bỏ chọn máy khỏi Toolbar chính + Ô màu đường cắt thứ 7 (`#2563EB`)** *(đã commit ở `183d7df`, có 5 bài test xUnit điều phối đa máy & clone IP)*.

### 5.2. Phần vừa hoàn thành code & pass xUnit nhưng CHƯA COMMIT (11 file trên máy cục bộ) **[Đã xác minh]**
- **S-Line v3 (Tách sang Tab `Đường bế` + Bật/tắt 2 chiều lúc gửi cắt + Bắc cầu vòng `≤ 8 mm` + Vòng vô cực `∞∞∞` cho mọi hình cơ bản & bố cục xếp so le):**
  - **Đã kiểm tra tự động:** Biên dịch sạch `0 Warning(s) / 0 Error(s)` và chạy `dotnet test` đạt **`84/84 Passed`** lúc `2026-12-07 16:56 +07:00`.
  - **Chưa kiểm tra thủ công bởi người dùng:** Chủ dự án chưa mở giao diện WPF chạy thử tay bản S-Line v3 và chưa bấm cắt thử trên máy K8 Pro / B13 Plus thực tế sau khi nâng cấp từ v2 lên v3 (vì ngay sau khi làm xong v3 thì chủ dự án yêu cầu xuất tài liệu bàn giao sang Codex).

### 5.3. Lỗi còn mở / Giới hạn kỹ thuật đã biết **[Đã xác minh]**
- **Không có lỗi build hay test fail nào đang mở** (`0 Warning, 0 Error, 84/84 Tests Passing`).
- **Các giới hạn chủ đích đã thông báo rõ với chủ dự án:**
  1. Hình tự do (`Freeform`) không nối cầu vòng S-Line để đảm bảo an toàn 100% không cắt phạm vào các chi tiết nhánh lõm phức tạp (theo đúng lựa chọn của chủ dự án).
  2. Giữa 2 hàng tem khác nhau của nhóm hình cong (`Tròn/Elip/Bo góc/Lục giác/Tam giác`), máy vẫn nhấc dao 1 lần khi chuyển hàng thay vì rạch dọc mép giấy ngoài cùng để giữ độ cứng hai biên tờ decal dưới bánh tỳ máy cắt.
  3. Khi tem xếp cách nhau (`0 < khe hở ≤ 8 mm`) và bật S-Line, đường cầu vòng sẽ cắt chia dải decal thừa giữa các tem thành từng hàng rời (không ảnh hưởng giao tem nguyên tờ, chỉ lưu ý nếu thợ muốn lột khung rác nguyên tấm).
  4. Nút `Lưu .PLT...` trong `CutOrderPreviewWindow` hiện lưu 1 file `.PLT` theo hệ quy chiếu của máy đang click chọn xem (`PreviewMachine`), chưa có nút xuất hàng loạt file `.PLT` nén ZIP cho nhiều dòng máy cùng lúc.

---

## 6. Quyết định và ràng buộc cần giữ

1. **Tuân thủ nghiêm ngặt [`AGENTS.md`](AGENTS.md) (Ponytail, lazy senior dev mode):** **[Đã xác minh]**
   - Luôn đọc hết các caller/test/export liên quan trước khi sửa; giải quyết toàn bộ yêu cầu bằng lượng code mới ít nhất, tận dụng helper có sẵn.
   - Mọi logic mới không tầm thường phải để lại ít nhất 1 bài test xUnit nhỏ.
   - Cuối mỗi câu trả lời với người dùng luôn có 1–2 dòng nêu rõ phần đã bỏ qua/chưa kiểm tra và rủi ro cần lưu ý.
2. **Không bao giờ đưa ô chọn máy cắt quay lại thanh Toolbar của `MainWindow`:** **[Do người dùng cung cấp]**
   - Quá trình tạo bế, xếp khổ và xuất PDF hoàn toàn độc lập với máy cắt. Mọi thao tác chọn máy (1 máy hay 30 máy) đều thực hiện trong `CutOrderPreviewWindow` (hoặc `CutterToolsWindow` khi test kỹ thuật).
3. **Không bao giờ để việc bật/tắt S-Line hay xoay hướng nạp giấy làm thay đổi `(ArtworkXMm, ArtworkYMm)`:** **[Do người dùng cung cấp + Đã xác minh]**
   - Tờ giấy có thể đã được in ra 500 tờ trước khi người vận hành mở form cắt và tick bật S-Line hoặc bấm xoay `90°/180°/270°`. Nếu làm xê dịch vị trí tem dù `0.5 mm`, toàn bộ lô giấy đã in sẽ bị cắt lệch hỏng.
   - *(Hướng đã thử rồi bỏ)*: Ở S-Line v2 từng thử ép `BuildVariants` đóng gói sát theo `CutContoursMm` riêng khi chọn chế độ S-Line khiến vị trí ảnh JPG bị dịch so với chế độ thường và phải sinh thêm logic clip lề trắng. Lên S-Line v3 đã **bỏ hoàn toàn** cách ép khung đó, chuyển sang bắc cầu vòng qua đúng khe hở sẵn có nên vị trí in bất biến `0.00 mm`.
4. **Không tô 2 màu khác nhau (Đỏ / Xanh) cho cùng 1 lớp dao cắt S-Line trên Canvas chính:** **[Do người dùng cung cấp]**
   - *(Hướng đã thử rồi bỏ)*: Ở S-Line v2 từng tô Sóng A màu Đỏ và Sóng B / nét dọc màu Xanh dương. Chủ dự án đã yêu cầu bỏ vì trên máy cắt công nghiệp **2 màu Đỏ và Xanh dùng để phân biệt 2 trụ dao vật lý khác nhau (trụ Cấn và trụ Cắt)** — để 2 màu cho cùng 1 dao cắt sẽ gây nhầm lẫn nghiêm trọng về sau. Tất cả đường cắt của 1 trụ dao phải vẽ đồng nhất theo 1 màu đang chọn trên thanh `Màu bế` (7 ô màu).
5. **Giữ nguyên vẹn chế độ `Xếp kẻ ô cắt thẳng (GridSharedCut)` cũ ở Tab 2 `Xếp khổ`:** **[Do người dùng cung cấp]**
   - Chủ dự án yêu cầu rõ không được xóa chức năng cắt đường thẳng băng qua từng hàng/cột kiểu cũ (`NestingMode.GridSharedCut`).

---

## 7. Việc Codex nên tiếp tục

### Ưu tiên P0 — Kiểm tra, nghiệm thu thực tế & Commit đợt S-Line v3 (11 file đang mở)
- **Điểm dừng hiện tại:** Đã hoàn tất 100% mã nguồn và bài test tự động (`84/84 Passed`, `0 Warning / 0 Error`) cho 11 file liệt kê tại Mục 2.2, chưa commit vào Git.
- **Các file cần mở kiểm tra ngay:**
  1. [`src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs`](src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs)
  2. [`src/PrintCutStudio.Core/Services/AutoNestingEngine.cs`](src/PrintCutStudio.Core/Services/AutoNestingEngine.cs) (hàm `RebuildSheetSLinePaths` & `BuildTransientSLineCutJob`)
  3. [`src/PrintCutStudio.App/ViewModels/MainViewModel.cs`](src/PrintCutStudio.App/ViewModels/MainViewModel.cs) (hàm `RefreshExistingSheetsSLineInPlace`)
  4. [`src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs`](src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs) (hàm `BuildEffectiveCutJob`)
- **Bước tiếp theo cho Codex:**
  1. Chạy `dotnet test .\PrintCutStudio.sln` để tự xác nhận `84/84` bài test xanh trên phiên làm việc mới.
  2. Hỏi chủ dự án mở app kiểm tra thực tế thao tác bật/tắt `Cắt liên tục S-Line` ở Tab 1 `Đường bế` và trong cửa sổ `Gửi lệnh cắt...` với các mẫu tem thật (Tròn sát cạnh, Tròn cách nhau `2–3 mm`, Tròn xếp tiết kiệm giấy so le tổ ong, Vuông/Chữ nhật, Hình tự do).
  3. Nếu chủ dự án xác nhận đạt (hoặc sau khi tinh chỉnh nhỏ theo phản hồi), dùng Git commit 11 file này (và cập nhật dòng trạng thái cũ trong `docs/ROADMAP_LAYOUT_LOCK.md` nếu tiện) rồi nhờ chủ dự án push qua GitHub Desktop.

### Ưu tiên P1 — Đồng bộ lại ghi chú trạng thái trong `docs/ROADMAP_LAYOUT_LOCK.md`
- Cập nhật dòng đầu file [`docs/ROADMAP_LAYOUT_LOCK.md`](docs/ROADMAP_LAYOUT_LOCK.md) từ *"tạm dừng"* sang *"Đã hoàn thành ở v1.2.0 (kèm mật khẩu PBKDF2-SHA256)"* để tài liệu trong repo khớp 100% với code.

### Ưu tiên P2 — Tối ưu hóa đường chạy dao CAM (Khi chủ dự án yêu cầu mở lại)
- Theo tài liệu [`docs/ROADMAP_TOOLPATH_OPTIMIZATION.md`](docs/ROADMAP_TOOLPATH_OPTIMIZATION.md): nâng cấp [`CutPathOptimizer.cs`](src/PrintCutStudio.Core/Services/CutPathOptimizer.cs) bằng quy hoạch động **DP Viterbi** chọn điểm hạ dao tối ưu toàn cục và hậu xử lý **`2-Opt`** gỡ các bước nhấc dao cắt chéo trong `StripMode` & `ReduceTravel`.

### Ưu tiên P3 — Hỗ trợ máy cắt 2 trụ dao (Dao Cấn + Dao Cắt) hoặc Cầu nối phần mềm thiết kế
- **Máy 2 trụ dao (Cấn + Cắt):** **[Còn thiếu thông tin — Cần chủ dự án cung cấp khi bắt đầu làm]** Cần chủ dự án cung cấp mẫu file `.PLT` thực tế xuất từ máy có 2 trụ dao (lệnh chọn trụ dao `SP1`/`SP2` hoặc mã `CMD:...` tương ứng của máy đó) để `PltProfileAnalyzer` và `ProfileCommandGenerator` học đúng lệnh chuyển trụ.
- **Universal Design-App Bridge (CorelDRAW / Illustrator / Affinity):** Theo [`docs/ROADMAP_DESIGN_APP_BRIDGE.md`](docs/ROADMAP_DESIGN_APP_BRIDGE.md).

---

## 8. Nguồn tham chiếu

| Nguồn / Đường dẫn | Loại | Mục đích sử dụng |
| :--- | :--- | :--- |
| [`AGENTS.md`](AGENTS.md) | Quy tắc bắt buộc | Quy chuẩn viết code tối giản, kiểm tra caller/edge-case và định dạng trả lời (Ponytail mode). |
| [`PrintCutStudio.sln`](PrintCutStudio.sln) | Solution | File solution gốc chứa 3 project `src/*` và 1 project `tests/*`. |
| [`src/PrintCutStudio.Core/Models/PrintCutModels.cs`](src/PrintCutStudio.Core/Models/PrintCutModels.cs) | Mã nguồn Core | Toàn bộ cấu trúc dữ liệu trung tâm: `PaperSheet`, `StickerDesign`, `NestedPlacement`, `NestedSheet`, `NestingOptions`, `CutJob`. |
| [`src/PrintCutStudio.Core/Services/AutoContourEngine.cs`](src/PrintCutStudio.Core/Services/AutoContourEngine.cs) & [`PrimitiveShapeFitter.cs`](src/PrintCutStudio.Core/Services/PrimitiveShapeFitter.cs) | Mã nguồn Core | Tách nền ảnh raster, vector hóa Potrace, bù lề Clipper2 và khớp đường cong Bézier cho 5 hình học cơ bản. |
| [`src/PrintCutStudio.Core/Services/AutoNestingEngine.cs`](src/PrintCutStudio.Core/Services/AutoNestingEngine.cs) | Mã nguồn Core | Lõi xếp khổ (`MaxRects`, `TrueShapeSaving` bitboard/tổ ong, `GridSharedCut`), né 4 bon góc và hậu xử lý S-Line tức thì. |
| [`src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs`](src/PrintCutStudio.Core/Services/SLineCutPathBuilder.cs) | Mã nguồn Core | Bộ dựng đường cắt liên tục S-Line v3 (bắc cầu vòng Cubic Bézier `≤ 8 mm` + vòng vô cực `∞∞∞` + kiểm tra va chạm 3 lớp). |
| [`src/PrintCutStudio.Core/Services/CutPathOptimizer.cs`](src/PrintCutStudio.Core/Services/CutPathOptimizer.cs) | Mã nguồn Core | Tối ưu thứ tự cắt theo hệ trục máy (`ReduceFeed`, `StripMode`, `ReduceTravel`, `None`, lỗ trong trước, cắt lặp `1×–3×`). |
| [`src/PrintCutStudio.Core/Services/SecuritySettingsRepository.cs`](src/PrintCutStudio.Core/Services/SecuritySettingsRepository.cs) | Mã nguồn Core | Băm & kiểm tra mật khẩu khóa bài cắt bằng `PBKDF2-HMAC-SHA256` (`100,000` vòng, salt ngẫu nhiên 16 byte). |
| [`src/PrintCutStudio.Drivers/Models/MachineProfile.cs`](src/PrintCutStudio.Drivers/Models/MachineProfile.cs) | Mã nguồn Drivers | Cấu hình máy cắt JSON: giao thức đôi (`Bon tròn` & `Bon chữ L`), `GroupName`, khổ tối đa 2 chiều (`MaxCarriageWidthMm`, `MaxFeedLengthMm`), nhân bản tự tăng IP. |
| [`src/PrintCutStudio.Drivers/Generation/ProfileCommandGenerator.cs`](src/PrintCutStudio.Drivers/Generation/ProfileCommandGenerator.cs) | Mã nguồn Drivers | Biến đổi `CutJob` (`mm`) sang byte lệnh riêng của từng máy cắt, xoay nạp giấy 4 hướng không lật gương và mã hóa cipher (`SWFXR`...). |
| [`src/PrintCutStudio.Drivers/Transport/MultiCutterDispatchService.cs`](src/PrintCutStudio.Drivers/Transport/MultiCutterDispatchService.cs) | Mã nguồn Drivers | Điều phối gửi lệnh cắt song song tối đa 8 luồng cho dàn hàng chục máy, chặn trùng IP/COM, hỗ trợ gửi lại riêng máy lỗi. |
| [`src/PrintCutStudio.Drivers/Profiles/PltProfileAnalyzer.cs`](src/PrintCutStudio.Drivers/Profiles/PltProfileAnalyzer.cs) & [`TwoFilePltCalibrator.cs`](src/PrintCutStudio.Drivers/Profiles/TwoFilePltCalibrator.cs) | Mã nguồn Drivers | Tự động học cấu hình máy cắt mới từ 1 file `.PLT` mẫu hoặc hiệu chuẩn tỷ lệ từ 2 file `50×50` & `100×100 mm`. |
| [`src/PrintCutStudio.Drivers/Export/PrintPdfExporter.cs`](src/PrintCutStudio.Drivers/Export/PrintPdfExporter.cs), [`PdfiumImpositionComposer.cs`](src/PrintCutStudio.Drivers/Export/PdfiumImpositionComposer.cs), [`NativePdfWriter.cs`](src/PrintCutStudio.Drivers/Export/NativePdfWriter.cs) | Mã nguồn Drivers | Xuất PDF in `1:1` bảo toàn vector/CMYK (`PDF 1.4`, `PDF/X-1a:2001`, `PDF/X-4`) kèm 4 bon vector `100% K`. |
| [`src/PrintCutStudio.Drivers/Projects/ProjectArchiveService.cs`](src/PrintCutStudio.Drivers/Projects/ProjectArchiveService.cs) | Mã nguồn Drivers | Lưu & đọc gói dự án tự chứa `.pcs` (ZIP chứa `summary.json`, `project.json`, `thumbnail.png` và tài nguyên gốc). |
| [`src/PrintCutStudio.App/DefaultProfiles/K8 Pro.json`](src/PrintCutStudio.App/DefaultProfiles/K8%20Pro.json) & [`B13 Plus.json`](src/PrintCutStudio.App/DefaultProfiles/B13%20Plus.json) | Cấu hình mẫu | Hai profile máy cắt mẫu chuẩn đi kèm ứng dụng (dùng để tham chiếu cấu trúc lệnh K8 Pro và B13 Plus). |
| [`src/PrintCutStudio.App/ViewModels/MainViewModel.cs`](src/PrintCutStudio.App/ViewModels/MainViewModel.cs) & [`MainWindow.xaml`](src/PrintCutStudio.App/MainWindow.xaml) | Giao diện chính | Logic và bố cục cửa sổ chính đa Tab, Tab 1 `Đường bế` (có S-Line), Tab 2 `Xếp khổ`, Khóa bố cục `Ctrl+L`. |
| [`src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs`](src/PrintCutStudio.App/ViewModels/CutOrderPreviewViewModel.cs) & [`CutOrderPreviewWindow.xaml`](src/PrintCutStudio.App/Views/CutOrderPreviewWindow.xaml) | Giao diện gửi cắt | Trung tâm Gửi lệnh cắt 3 cột: chọn dàn máy, mô phỏng đường dao, xoay hướng đặt giấy và bật/tắt S-Line trực tiếp lúc cắt. |
| [`tests/PrintCutStudio.Tests/Phase2PrintCutEngineTests.cs`](tests/PrintCutStudio.Tests/Phase2PrintCutEngineTests.cs) | Kiểm thử xUnit | Bộ kiểm thử hồi quy chính bao phủ xếp khổ, né bon, PDF, `.pcs`, khóa bài, S-Line v3 và điều phối đa máy cắt. |
| [`docs/ROADMAP_TOOLPATH_OPTIMIZATION.md`](docs/ROADMAP_TOOLPATH_OPTIMIZATION.md) | Tài liệu Roadmap | Thiết kế thuật toán DP Viterbi & `2-Opt` tối ưu quãng đường nhấc dao cho giai đoạn sau. |
| [`docs/ROADMAP_DESIGN_APP_BRIDGE.md`](docs/ROADMAP_DESIGN_APP_BRIDGE.md) | Tài liệu Roadmap | Thiết kế cầu nối HTTP cục bộ kết nối CorelDRAW, Adobe Illustrator và Affinity 3.3+. |
| [`docs/ROADMAP_LAYOUT_LOCK.md`](docs/ROADMAP_LAYOUT_LOCK.md) | Tài liệu lịch sử | Bản phác thảo ban đầu của tính năng Khóa bố cục *(lưu ý: tính năng thực tế đã được code xong kèm mật khẩu ở `v1.2.0`)*. |
