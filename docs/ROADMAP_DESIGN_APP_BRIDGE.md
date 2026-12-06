# Roadmap Giai đoạn sau: Cầu nối phần mềm thiết kế (Universal Design-App Bridge)

> **Trạng thái:** Ghi nhận cho giai đoạn sau — ưu tiên hoàn thiện **PrintCutStudio chạy độc lập** trước, sau đó mới triển khai cầu nối.

## 1. Mục tiêu kiến trúc
Xây dựng **1 cổng cầu nối cục bộ duy nhất** trong `PrintCutStudio` để **CorelDRAW**, **Adobe Illustrator** và **Affinity 3.3+** đều dùng chung 1 giao thức HTTP + JSON, không phải viết lại thuật toán hay plugin nặng cho từng hãng:

- **95% nghiệp vụ nằm ở PrintCutStudio:** Tạo đường bế tự động, chuẩn hóa hình học, bù lề, xếp khổ, né 4 bon, sắp xếp thứ tự cắt, xoay nạp giấy `Rotate90CW` (270°), gửi máy cắt (K8 Pro / B13 Plus / USB / TCP) và lưu dự án `.pcs`.
- **Mỗi phần mềm thiết kế chỉ cần 1 đầu nối mỏng (~80–120 dòng)** gọi vào `http://127.0.0.1:<port>/bridge/v1/...`.

---

## 2. Hai luồng nghiệp vụ chính

### Luồng A — Gửi đối tượng chọn sang PrintCutStudio (bế + xếp khổ + tạo bon) → Trả ngược về app thiết kế
1. **Chiều đi (Design App → PrintCutStudio):**
   - Người dùng chọn 1 hoặc nhiều đối tượng → bấm nút gửi.
   - Connector xuất đối tượng chọn sang **PDF vector (giữ nguyên hệ màu CMYK)** + kích thước thật (`mm`) và gọi Bridge (tự khởi chạy `PrintCutStudio.exe` nếu app chưa mở).
2. **Xử lý trong PrintCutStudio:**
   - Tự tạo đường bế, xếp khổ giấy (vd. `320×420` / `320×480 mm`), gắn 4 bon đúng chuẩn.
3. **Chiều về (PrintCutStudio → Design App):**
   - Trả về **đồng thời 2 dạng dữ liệu**:
     - **JSON bố cục + đường bế Bézier:** `{ paper, marks, placements[{ sourceId, xMm, yMm, rotationDeg }], cutPathsMm[] }` để Corel / Illustrator / Affinity **nhân bản trực tiếp đối tượng gốc** (giữ 100% vector, CMYK, Pantone, font, PowerClip/hiệu ứng gốc) và tự tạo 2 layer riêng `Registration_Marks` + `CutContour`.
     - **File PDF vector hoàn chỉnh (3 layer)** làm phương án dự phòng/nhập trực tiếp.
   - PrintCutStudio vẫn giữ sẵn dữ liệu cắt (`.pcs`) để cắt khớp **0.00 mm**.

### Luồng B — Đã có đường bế + 4 bon trong app thiết kế → Đẩy thẳng sang PrintCutStudio để CẮT
1. Người dùng chọn đường cắt + 4 bon (hoặc theo quy ước tên layer `CutContour` và `RegMarks`) → bấm **"Cắt bằng PrintCutStudio"**.
2. Connector gửi JSON tọa độ (`mm`):
   - `paperWidthMm`, `paperHeightMm`
   - `markType` (`Circle` / `CornerL`) và tọa độ 4 bon (`marginTop/Bottom/Left/Right` hoặc 4 tâm bon)
   - `cutPaths[]` (các đường cắt polyline/Bézier theo đơn vị `mm`)
3. PrintCutStudio bật thẳng cửa sổ **Xem trước & Sắp xếp thứ tự cắt** (khổ đứng, `None` / `ReduceFeed` / `StripMode` / `ReduceTravel`, `Rotate90CW`, cắt lặp `1×/2×/3×`) → gửi thẳng xuống **K8 Pro / B13 Plus**, kèm tùy chọn tự lưu `.pcs` để cắt lại sau.

---

## 3. Đặc tả Bridge cục bộ (tối giản & an toàn)
- **Địa chỉ:** Chỉ lắng nghe nội bộ `http://127.0.0.1:<port>/bridge/v1/` (không mở ra mạng LAN).
- **Endpoints chính:**
  - `GET /bridge/v1/health` — kiểm tra PrintCutStudio đang chạy (nếu chưa thì connector tự bật `.exe`).
  - `POST /bridge/v1/cut-direct` — nhận dữ liệu Luồng B, mở ngay `CutOrderPreviewWindow`.
  - `POST /bridge/v1/layout-session` — nhận tem chọn Luồng A, chờ người dùng chỉnh xong và bấm **"Trả về app thiết kế"** (hoặc trả `sessionId` để lấy kết quả qua `GET /bridge/v1/layout-session/{id}`).
- **File tạm trao đổi:** lưu trong `%TEMP%\PrintCutStudio\Bridge\` và tự dọn dẹp sau phiên.

---

## 4. Kế hoạch Connector cho 3 phần mềm thiết kế

| Phần mềm | Công nghệ Connector | Giao tiếp Bridge | Lưu ý kỹ thuật quan trọng |
| :--- | :--- | :--- | :--- |
| **CorelDRAW** (X7 → 2025) | 1 file **VBA Macro `.gms`** (gắn nút toolbar) | `MSXML2.XMLHTTP` | Dùng Late-Binding COM để chạy xuyên suốt X7–2025 không lỗi lệch phiên bản DLL như C# Add-in. |
| **Adobe Illustrator** (CC) | 1 file **ExtendScript `.jsx`** (hoặc UXP Panel mỏng) | `fetch` / `Socket` | Xuất PDF/SVG + nhận JSON nhân bản đối tượng AI gốc hoặc Place PDF. |
| **Affinity 3.3+** (SDK 3.3.3+) | 1 file **JavaScript `.js`** trong Scripts Panel | `fetch()` chuẩn | Dùng `doc.export()` (PDF/X, SVG), `selectedLayers`, `layer.geometry`, gom 1 bước Undo. Cần đối chiếu `affinity.d.ts` (API dùng chính tả Anh-Anh như `colour`/`centre`; người dùng bật 1 lần quyền `Network requests` & `File system` trong `Settings → Scripting`; vì script chạy on-demand không chạy nền, Luồng A dùng `await fetch()` hoặc tách 2 nút *Gửi sang* / *Nhận về*). |

---

## 5. Thứ tự triển khai khi bắt đầu làm
1. **Chặng 1 (MVP):** Viết `LocalBridgeServer` trong `PrintCutStudio` + **Luồng B** (nhận bế & 4 bon từ CorelDRAW cắt trực tiếp trên K8 Pro / B13 Plus, kiểm chuẩn `0.00 mm`).
2. **Chặng 2:** Bổ sung **Luồng A** (gửi tem chọn từ CorelDRAW → PrintCutStudio bế/xếp khổ → trả bố cục nhân bản gốc + layer `CutContour`/`RegMarks` về CorelDRAW).
3. **Chặng 3:** Viết thêm 2 connector mỏng cho **Affinity 3.3+** (`.js`) và **Adobe Illustrator** (`.jsx`) dùng lại nguyên xi cùng Bridge.
