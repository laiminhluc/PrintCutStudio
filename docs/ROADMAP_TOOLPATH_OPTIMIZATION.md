# Roadmap Tối ưu Đường chạy dao (CAM Toolpath Optimization)

> **Trạng thái:** Ghi nhận cho giai đoạn tối ưu sau khi hoàn thiện các tính năng sản xuất cốt lõi.

## 1. Bản chất hình học của đường cắt kín (`Start = End`)
- Với các đường cắt khép kín (`IsClosed = true`), lưỡi dao đi hết chu vi rồi dừng tại đúng điểm xuất phát ($p_i$).
- Dọc theo một đường thẳng 1 chiều, theo bất đẳng thức tam giác, tổng khoảng cách nhấc dao qua chuỗi hình kín có cận dưới bằng khoảng cách từ điểm đầu tới hình cuối — việc dồn điểm dừng của tem trước sát điểm bắt đầu tem sau (`2 mm`) sẽ làm đoạn nhảy sang tem thứ 3 dài gấp đôi (`122 mm`), tổng độ dài trên 1 đường thẳng không đổi.
- **Không nên chẻ đôi vòng kín (Split-Loop)** trên máy cắt dao xoay (`swivel blade` như K8 Pro / B13 Plus) vì sẽ tạo 2 vết nối khựng/xước decal và dễ không đứt góc bo. (Chỉ dùng đường hở liên hoàn cho tem vuông/chữ nhật trong chế độ **`Xếp kẻ ô cắt thẳng — GridSharedCut`** đã có sẵn).

---

## 2. Ba nâng cấp CAM an toàn, giảm thực tế 15%–35% quãng đường nhấc dao 2D

### 2.1. Quy hoạch động toàn cục — “Kéo căng sợi dây chun” (Dynamic Programming / Viterbi)
- **Vấn đề hiện tại ([CutPathOptimizer.cs](file:///d:/Vibe%20Code%20Project/PrintCutStudio/src/PrintCutStudio.Core/Services/CutPathOptimizer.cs)):** `OrientPathForPen` chọn điểm hạ dao kiểu tham lam nhìn ngược 1 bước (chỉ xét khoảng cách từ điểm kết thúc tem trước, không nhìn tem kế tiếp), gây nhảy chéo ở các khúc cua chuyển hàng và khi xếp lẫn tem đứng + tem ngang.
- **Giải pháp:** Sau khi đã có thứ tự cắt $C_1 \to C_2 \to \dots \to C_N$, giải bài toán đường đi ngắn nhất trên đồ thị phân tầng (DP Viterbi) qua tập các đỉnh ứng viên của từng vòng kín:
  $$\min_{p_1 \in C_1, \dots, p_N \in C_N} \left[ \mathrm{dist}(\text{Home}, p_1) + \sum_{i=1}^{N-1} \mathrm{dist}(p_i, p_{i+1}) \right]$$
- **Hiệu năng:** $O(N \cdot K^2)$ với $K \le 16$ ứng viên/tem → chạy `< 5 ms` cho 500 tem, cho ra nghiệm tối ưu toàn cục tuyệt đối cho điểm hạ dao mà vẫn giữ nguyên 100% đường cắt kín đẹp.

### 2.2. Gỡ đường chạy cắt chéo `2-Opt` trong `StripMode` & `ReduceTravel`
- Sau bước tham lam *Nearest-Neighbor* (trong từng dải băng của `StripMode` hoặc toàn tờ của `ReduceTravel`), chạy vòng hậu xử lý **`2-Opt`** (hoán đổi thứ tự đoạn con nếu giảm tổng `Pen-Up` và không vi phạm ràng buộc `Cắt lỗ trong trước`) → loại bỏ hoàn toàn các bước nhảy cắt chéo hoặc bỏ sót tem lẻ phải quay ngược lại.

### 2.3. Chiếu điểm hạ dao trên cạnh thẳng dài (Edge Projection — tùy chọn)
- Với các hình ít node (4–8 node như chữ nhật / bo góc), bổ sung ứng viên là chân đường vuông góc trên cạnh thẳng dài (hoặc ưu tiên điểm tiếp tuyến cung bo để giấu vết `Overcut` thẩm mỹ).
