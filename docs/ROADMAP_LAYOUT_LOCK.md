# Roadmap Tính năng: Khóa Bố cục Sản xuất (Production Layout Lock)

> **Trạng thái:** Ghi nhận sẵn sàng triển khai — tạm dừng theo yêu cầu để ưu tiên tính năng khác, sẽ gọi lại khi cần.

## 1. Mục tiêu
Ngăn chặn tuyệt đối tình huống **tờ in đã chạy ra khỏi máy in** nhưng người vận hành lỡ tay chạm slider, cuộn chuột `NumericUpDown`, đổi kiểu bon, thêm/xóa tem hoặc đổi khổ giấy làm lệch đường cắt so với bản in thực tế.

Khi bật **Khóa**, toàn bộ vị trí tem, đường bế, khổ giấy và 4 bon được đóng băng **`0.00 mm`** — chỉ cho phép **Lưu bài, Xuất PDF in 1:1, Lưu .PLT, Xem trước thứ tự cắt và Gửi lệnh cắt**.

---

## 2. Vị trí & Trải nghiệm Giao diện (UI)
- **Vị trí:** Đặt ngay trên **thanh bar phía trên đầu khung Canvas** (`MainWindow.xaml`, cùng hàng với phân trang `Tờ 1/1` bên trái và `Màu bế` / `Lớp hiển thị` bên phải).
- **Biểu tượng:** Icon ổ khóa **vector Path** sắc nét (ổ khóa mở / ổ khóa đóng), hỗ trợ phím tắt **`Ctrl+L`**:
  - **Mở khóa (`IsLayoutLocked = false`):** Nút gọn màu trung tính (`Mở khóa`).
  - **Đã khóa (`IsLayoutLocked = true`):** Nút nổi bật màu **Vàng cam hổ phách (`#D97706`)** với chữ `Đã khóa bố cục` + viền cảnh báo mảnh trên đầu khung Canvas + dấu thời gian khóa (`Đã khóa lúc HH:mm`).

---

## 3. Bản đồ Độ phủ Khóa (2 lớp bảo vệ: UI + ViewModel Guard)

### A. Các thao tác BỊ KHÓA CỨNG khi `IsLayoutLocked == true`
| Khu vực | Thành phần bị vô hiệu hóa (`IsEnabled="{Binding IsLayoutEditable}"`) |
| :--- | :--- |
| **Thanh công cụ & Menu** | `+ Nhập file` (`ImportDesignFilesCommand`), `Menu Khổ giấy → Đảo chiều Ngang/Dọc`, áp dụng thay đổi từ `Quản lý khổ giấy` |
| **Cột trái (`Tem hiện tại`)** | `Xóa hết`, `Xóa tem đang chọn`, sửa `Rộng (mm)`, `Cao (mm)`, `SL`, `Khóa tỷ lệ` *(vẫn bấm chọn tem để xem thông số được)* |
| **Cột phải — Tab `Đường bế`** | `Kiểu khuôn bế`, `Bo góc (Corner Radius)`, `Bù lề offset`, `Làm mượt đường bế`, `Ngưỡng tách nền`, `Cắt cả lỗ rỗng`, `Áp dụng đường bế cho TẤT CẢ tem` |
| **Cột phải — Tab `Xếp khổ`** | Chọn khổ preset, `Rộng/Cao giấy`, `Đảo chiều`, 3 chế độ xếp khổ, `Cắt lố rìa (Extend)`, `Phủ đầy/Đúng SL`, `Khoảng cách tem`, `Góc xoay cho phép`, `Né 4 bon`, `Né bon (mm)`, `Kiểu bon (Tròn / Chữ L)`, toàn bộ `Lề giấy vùng in` & `Khoảng cách 4 bon` |
| **Chặn tận gốc trong `MainViewModel.cs`** | Hard-guard ở đầu `ScheduleAutoNesting()`, `RegenerateSelectedContour()`, `ApplyContourToAll()`, `SwapPaperOrientation()`, `ApplySelectedPaperPreset()`, `ImportDesignFiles()`, `ClearAllStickers()`, `RemoveSelectedSticker()` → tuyệt đối không tái tính toán hay làm xê dịch `_nestedSheets` |

### B. Các thao tác VẪN HOẠT ĐỘNG khi đang Khóa
- **Đầu ra sản xuất:** `Lưu bài (Ctrl+S)`, `Lưu thành .pcs...`, `Xuất PDF in 1:1`, `Lưu .PLT...`, `Xem trước & Sắp xếp thứ tự cắt`, `Cắt tờ hiện tại`.
- **Chuyển đổi máy cắt (K8 Pro ↔ B13 Plus):** `OnSelectedProfileChanged` trong `MainViewModel.cs` giữ nguyên giấy/bon/vị trí tem (Paper-first), không gây xê dịch `0.00 mm`.
- **Quan sát & Điều hướng:** Zoom (`Vừa khung`, `+`, `-`, pan/zoom Canvas), chuyển tờ (`◀ Tờ trước` / `Tờ sau ▶`), đổi `Màu bế`, bật/tắt `Lớp hiển thị ▾`, đổi Sáng/Tối, duyệt & mở bài khác trong tab `Bài đã lưu`.

---

## 4. Các Mở rộng Độ phủ Đề xuất
1. **Lưu trạng thái Khóa vĩnh viễn vào file `.pcs` (`ProjectDocument.IsLocked`, `LockedUtc`, `ProjectSummary.IsLocked`):**
   - Mở lại bài `.pcs` đã khóa từ tab `Bài đã lưu` sẽ tự động khóa sẵn.
   - Hiện biểu tượng ổ khóa nhỏ 🔒 trên thẻ bài trong danh sách `Bài đã lưu`.
   - Hỏi xác nhận mạnh hơn nếu người dùng bấm nút `✕` xóa một bài đang ở trạng thái Khóa.
2. **Tự động Khóa ngay sau khi `Xuất PDF in 1:1` thành công:**
   - Tự đóng ổ khóa ngay khi xuất file in (cùng lúc auto-save `.pcs`) để tránh quên khóa sau khi chuyển file qua máy in.
3. **Hỏi xác nhận 1 bước khi Mở khóa:**
   - Bấm **Khóa** ăn ngay trong 1 click; bấm **Mở khóa** hiện hộp thoại xác nhận chống lỡ tay làm lệch bản đã in.
4. **Dấu thời gian chốt bài (Snapshot Badge):**
   - Ghi nhận `LockedUtc` và hiển thị `Đã khóa lúc HH:mm · N tem · W×H mm` ở Tooltip / thanh trạng thái.

---

## 5. Các câu hỏi cần chốt trước khi bắt tay vào code
1. **Auto-Lock sau khi Xuất PDF in 1:1:** Bật tự động khóa sau khi xuất PDF hay chỉ khóa thủ công?
2. **Lưu cờ khóa vào `.pcs`:** Lưu vĩnh viễn kèm icon 🔒 + cảnh báo khi xóa `✕` trong `Bài đã lưu`, hay chỉ lưu tạm trong phiên mở app?
3. **Xác nhận khi Mở khóa:** Có bật hộp thoại hỏi *"Có chắc muốn mở khóa?"* hay bật/tắt 1 click?
4. **Phạm vi máy cắt khi Khóa:** Cho phép đổi máy `K8 Pro ↔ B13 Plus` và chỉnh thứ tự cắt / số lượt `1×/2×/3×` *(khuyên dùng — không lệch 0.00 mm)*, hay khóa luôn cả ComboBox chọn máy?

---

## 6. File dự kiến chạm tới khi triển khai
- `src\PrintCutStudio.Core\Models\ProjectFileModels.cs` (`IsLocked`, `LockedUtc` trên `ProjectDocument` & `ProjectSummary`)
- `src\PrintCutStudio.Drivers\Projects\ProjectArchiveService.cs` (ghi/đọc cờ khóa trong `summary.json` & `project.json`)
- `src\PrintCutStudio.App\Models\SavedProjectItem.cs` (thuộc tính `IsLocked` cho icon trên danh sách `Bài đã lưu`)
- `src\PrintCutStudio.App\ViewModels\MainViewModel.cs` (`IsLayoutLocked`, `IsLayoutEditable`, `ToggleLayoutLockCommand`, hard-guards, lưu/khôi phục khi mở `.pcs`)
- `src\PrintCutStudio.App\MainWindow.xaml` (nút ổ khóa vector trên thanh Canvas + binding `IsEnabled="{Binding IsLayoutEditable}"` + `KeyBinding Ctrl+L` + icon khóa trên thẻ `Bài đã lưu`)
- `tests\PrintCutStudio.Tests\Phase2PrintCutEngineTests.cs` (test round-trip `.pcs` giữ nguyên cờ `IsLocked` / `LockedUtc`)
