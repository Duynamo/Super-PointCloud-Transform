# KẾ HOẠCH TRIỂN KHAI: ĐỒNG BỘ TỌA ĐỘ BIM & VIZ TRONG `SuperPCTransform`

> Tài liệu kế hoạch kỹ thuật dành riêng cho dự án **Super-PointCloud-Transform** (C# WPF `.NET 8` + Rust CLI `pc_transform_cli`), đồng bộ với đặc tả XML v2 từ `addins_ExportPCTransform` (`BRIEF_BIM_VIZ_COORDINATE_SYNC.md`).

---

## 1. Mục tiêu & Nguyên tắc cốt lõi
- **Tuyệt đối không sửa file gốc:** Mọi file Point Cloud (`.e57`, `.las`, `.laz`) chỉ đọc làm đầu vào và luôn xuất ra file mới tại thư mục Output riêng (`Baked_BIM` / `Baked_Viz` hoặc do người dùng chọn).
- **Bake 1 lần duy nhất:** Từ file Point Cloud gốc + file XML từ Revit, tính toán xong ma trận tổng hợp trên C# rồi gọi Rust CLI `bake` **1 lần duy nhất** (không qua 2 lần đọc/ghi gây chậm và mất độ chính xác).
- **Tách rõ 2 luồng sử dụng bằng 2 Tab độc lập:**
  - **Tab 1 — BIM Coordination (Revit / Navisworks / Revizto / IFC):** Bake theo **Shared Coordinates** (`<SharedMatrix4x4>`).
  - **Tab 2 — Visualization (3ds Max / Twinmotion):** Bake về quanh gốc **`(0, 0, 0)`** (`<InternalMatrix4x4>` để khớp FBX xuất từ Revit, hoặc dịch chuyển theo điểm mốc tùy chọn) để tránh lỗi sai số `float 32-bit`.
- **Tương thích ngược XML v1:** Các file XML cũ chỉ có `<Matrix4x4>`, `<Matrix>` hoặc `Origin + BasisX/Y/Z` vẫn hoạt động bình thường.

---

## 2. Phạm vi thay đổi theo từng thành phần

### 2.1. Engine Rust (`engine/src/main.rs`)
- **Không cần sửa logic toán học cốt lõi** của `inspect` và `bake`:
  - `bake` tiếp tục nhận 1 ma trận 4×4 row-major (đơn vị mét) qua `--matrix`.
  - Tiếp tục giữ cơ chế `ensure_different_paths` chặn ghi đè file gốc, ép tọa độ E57 sang `Double`, chuẩn hóa `index_bounds` cho CloudCompare, và cập nhật header offset cho LAS/LAZ.

### 2.2. Models (`SuperPCTransform/Models/TransformModels.cs`)
1. **Thêm model `ProjectCoordinatesInfo`:**
   - `SchemaVersion` (int, mặc định `1`, XML mới là `2`).
   - `AngleDegrees` (góc xoay True North).
   - `SharedTransformMatrix` (`double[16]`, tùy chọn nếu có `<SharedTransform>`).
   - `ProjectBasePointInternal` (`double[3]`), `ProjectBasePointShared` (`double[3]`).
   - `SurveyPointInternal` (`double[3]`), `SurveyPointShared` (`double[3]`).
2. **Mở rộng `XmlTransformEntry`:**
   - `EntryKind`: `"PointCloud"` hoặc `"LinkedFile"` (để phân biệt `<PointCloud>` với `<LinkedFile>` như `RVT`, `IFC`, `DWG`, `DXF`, `DGN`, `SAT`, `SKP` — tránh đưa nhầm CAD/Revit link vào danh sách cần bake Point Cloud, nhưng vẫn có thể dùng làm điểm mốc tham chiếu).
   - `InternalMatrix` (`double[16]?`) và `SharedMatrix` (`double[16]?`), kèm `Matrix` mặc định (tương thích ngược XML v1).
   - `OriginInternal` (`double[3]`), `OriginShared` (`double[3]`).
   - Thuộc tính bổ sung nếu có trong XML: `LinkType`, `FilePath`, `Scale` (`double[3]`), `IsMirrored`, `IsViewSpecific` (`2D-VIEW`).
3. **Cập nhật `MappedItem`:**
   - Thêm thuộc tính hỗ trợ tính ma trận hiệu dụng (`EffectiveMatrix`) theo Tab/chế độ đang chọn để hiển thị preview trước khi Bake.

### 2.3. XML Parser (`SuperPCTransform/Services/XmlTransformParser.cs`)
1. **Hỗ trợ cả XML schema v1 và v2:**
   - Đọc attribute `schema` trên `<PointCloudTransforms>` (nếu có).
   - Parse khối `<ProjectCoordinates>` (nếu tồn tại): `ProjectPosition`, `SharedTransform`, `ProjectBasePoint` (`InternalPosition`, `SharedPosition`), `SurveyPoint` (`InternalPosition`, `SharedPosition`).
2. **Parse `<PointCloud>` và `<LinkedFile>`:**
   - Đọc tách biệt `<InternalMatrix4x4>`, `<SharedMatrix4x4>`, và fallback `<Matrix4x4>` / `<Matrix>` / `Origin + BasisX/Y/Z`.
   - **Phân tách nghiêm ngặt theo `schema` (chống nhầm hệ quy chiếu):**
     - Khi `schema="2"`: Tab BIM **chỉ đọc `<SharedMatrix4x4>`** (tuyệt đối không fallback nhầm sang `<Matrix4x4>` vì ở v2 thẻ `<Matrix4x4>` lưu theo Internal Origin); Tab Viz mặc định đọc `<InternalMatrix4x4>` (hoặc tính tương đối từ `<SharedMatrix4x4>`).
     - Khi XML không có `schema` (XML v1 cũ): Đọc `<Matrix4x4>` và gắn nhãn trạng thái `Legacy XML v1` để người dùng biết rõ.
   - Đảm bảo `CultureInfo.InvariantCulture` khi parse toàn bộ số thực.
   - Lọc mặc định chỉ lấy `EntryKind == "PointCloud"` đưa vào danh sách Auto-Map của Point Cloud (các `<LinkedFile>` lưu riêng để hiển thị tham khảo hoặc chọn làm mốc tọa độ nếu cần).

### 2.4. Giao diện & Luồng xử lý 2 Tab (`MainWindow.xaml` & `MainWindow.xaml.cs`)
1. **Tái cấu trúc tránh lặp code:**
   - Dùng chung `AutoMapperService`, `XmlTransformParser`, `RustCliService` và phần khung hiển thị danh sách Mapped / Unmapped / Inspector (có thể tách thành `UserControl` hoặc dùng chung logic binding theo Tab đang active).
   - Mỗi Tab giữ **thư mục Output mặc định riêng**:
     - Tab 1 (BIM): `<PcFolder>\Baked_BIM`
     - Tab 2 (Viz): `<PcFolder>\Baked_Viz`
2. **Tab 1 — BIM Coordination (Revit / Navisworks / Revizto):**
   - Giao diện gọn giống hiện tại, mặc định áp dụng `SharedMatrix` (hiển thị rõ đang dùng hệ tọa độ nào: `Shared` hoặc `Legacy XML v1`).
3. **Tab 2 — Visualization (3ds Max / Twinmotion):**
   - **Chọn chế độ gốc Viz (Viz Origin Mode):**
     1. **Internal Origin (Khớp Revit FBX — mặc định khi XML có `<InternalMatrix4x4>`):** Dùng trực tiếp `<InternalMatrix4x4>`, tự động khớp cả vị trí `(0,0,0)` lẫn góc xoay `Project North` (không cần nhập offset tay).
     2. **Project Base Point / Shared Site (từ `<ProjectCoordinates>`):** Kéo tọa độ từ `<SharedMatrix4x4>` về quanh `ProjectBasePoint` bằng phép nhân nghịch đảo đầy đủ $M_{\text{origin}}^{-1} \times M_{\text{shared}}$ (xử lý **cả tịnh tiến lẫn góc xoay `True North`** nếu có `SharedTransform`, tránh tình trạng trùng điểm gốc nhưng bị xoay lệch so với FBX).
     3. **Chọn từ mục trong XML / Nhập tay `(X₀, Y₀, Z₀)`:** Tính ma trận $M_{\text{viz}} = T(-X_0, -Y_0, -Z_0) \times M_{\text{shared}}$ (hiển thị cảnh báo nếu dự án có `AngleDegrees != 0` nhưng chỉ trừ tịnh tiến mà không xoay ngược True North).
   - **An toàn & Chống nhầm lẫn:**
     - **Không để `(0, 0, 0)` chạy im lặng** ở chế độ nhập tay/mốc: nếu sau tính toán tọa độ đầu ra vẫn có `|X| > 10,000 m` hoặc `|Y| > 10,000 m` (hoặc `Z > 10,000 m`), hiển thị **cảnh báo màu vàng** trên UI (*"Tọa độ vẫn cách xa gốc (0,0,0), có thể gây sai số float 32-bit trong 3ds Max / Twinmotion"*).
   - **Inspector nâng cao trên Tab 2:**
     - Hiển thị song song:
       - `Shared Origin (m)` (tọa độ BIM)
       - `Viz Origin sau Shift (m)` (tọa độ thực tế sẽ ghi vào file Point Cloud)
     - Giúp người dùng kiểm tra ngay tọa độ đã về gần `(0, 0, 0)` chưa trước khi bấm **Bake All**.

### 2.5. Auto-Mapper (`SuperPCTransform/Services/AutoMapperService.cs`)
- Hiện tại ngưỡng Fuzzy Match (`>= 0.45`) khá thấp, dễ ghép nhầm các file có tên gần giống nhau (ví dụ `Tang1_ZoneA.e57` vs `Tang2_ZoneA.e57`) khi thiếu file trong thư mục.
- Cần bổ sung phân loại/cảnh báo trực quan trên `DataGrid` cho các dòng khớp mờ có độ tương đồng thấp (ví dụ tô màu cảnh báo khi `Fuzzy < 85%`, hoặc cho phép lọc/kiểm tra lại trước khi Bake All).

### 2.6. Đa ngôn ngữ (`SuperPCTransform/Resources/Strings.*.xaml`)
- Cập nhật đồng bộ key cho cả 3 ngôn ngữ (`Strings.en.xaml`, `Strings.vi.xaml`, `Strings.ja.xaml`):
  - Tên 2 Tab (`TabBimTitle`, `TabVizTitle`).
  - Các nhãn chế độ Viz Origin, nút *Pick from 1st Item*, nhãn Inspector (`Shared Origin` / `Viz Origin`), cảnh báo Fuzzy thấp và thông báo cảnh báo tọa độ lớn.

---

## 3. Các điểm nghẽn kỹ thuật dễ gây sai gốc & Biện pháp phòng tránh

| # | Điểm nghẽn / Rủi ro | Hậu quả nếu dính | Biện pháp phòng tránh |
|---|---|---|---|
| 1 | **Chiều & thứ tự nhân `GetTotalTransform()`** bên Revit Add-in (thuận vs `.Inverse`, `A*B` vs `B*A`). | Khi có xoay `True North != 0°` và dời `Survey Point`, điểm bị xoay sai tâm, lệch hàng km. | Kiểm chứng bắt buộc trên file Revit mẫu có cả dời Survey Point lẫn xoay True North (vd `30°`), đối chiếu *Report Shared Coordinates*. |
| 2 | **Quên xoay ngược `True North`** ở Tab 2 khi dùng offset `(X₀, Y₀, Z₀)` từ `<SharedMatrix4x4>`. | Tọa độ về gần `(0,0,0)` nhưng bị xoay lệch góc True North so với FBX của Revit. | Ưu tiên mặc định `<InternalMatrix4x4>` để khớp FBX; nếu kéo từ Shared theo mốc có góc xoay thì nhân $M_{\text{origin}}^{-1} \times M_{\text{shared}}$. |
| 3 | **Lệch gốc nội bộ giữa `.rcs` (trong Revit) và `.e57` / `.las` gốc** (`mul_mat4(mat, &scan_mat)` trong `main.rs`; nguy cơ tràn `i32` ở LAS/LAZ nếu `scale` quá nhỏ). | Bake E57 bị áp pose 2 lần hoặc lệch gốc nếu ReCap đã *Update Origin* khác file gốc; LAS/LAZ mất chính xác hoặc lỗi ghi. | Kiểm tra `Inspect` trên `.e57` trước khi bake (xem `scan_mat` có khác Identity không); giữ nguyên file gốc để đối chiếu. |
| 4 | **Fallback nhầm `<Matrix4x4>` vs `<SharedMatrix4x4>`** trong `XmlTransformParser.cs`. | Tab 1 (BIM) đọc nhầm tọa độ Internal của XML v2 thay vì Shared Coordinates. | Phân nhánh rõ theo `schema="2"` vs XML v1 (Legacy); không dùng `<Matrix4x4>` làm fallback cho Tab 1 khi đang là XML v2. |
| 5 | **Fuzzy Match ngưỡng `45%`** ghép nhầm file tên gần giống nhau. | Bake nhầm ma trận của khu vực/tầng khác vào file Point Cloud. | Cảnh báo màu nổi bật các dòng `Fuzzy < 85%` để người dùng xác nhận thủ công. |
| 6 | **Sai thiết lập ở phần mềm đích (3ds Max / Twinmotion).** | Lệch tỉ lệ 1000× hoặc Twinmotion tự dời Point Cloud về tâm Bounding Box riêng. | Ghi chú rõ trên UI Tab 2: chọn đơn vị **Meters** và **tắt** *Center to Origin / Bounding Box Center* khi import. |

---

## 4. Lưu ý kỹ thuật khi triển khai
1. **Dọn đường dẫn cứng trong `RustCliService.cs`:** Kiểm tra lại danh sách `candidates` trong `FindCliPath()` (hiện còn đường dẫn cứng máy cá nhân `C:\Users\95053\...`), giữ đường dẫn tương đối cạnh `.exe` và `engine\target\release\pc_transform_cli.exe`.
2. **Đơn vị ma trận:** Mọi ma trận truyền xuống `pc_transform_cli` qua `--matrix` phải luôn ở đơn vị **mét** (row-major, 16 số thực `G17` với `CultureInfo.InvariantCulture`).
3. **Hướng dẫn người dùng trên UI Tab 2:** Ghi chú ngắn gọn nhắc user khi import vào **3ds Max / Twinmotion** chọn đơn vị **Meters** và **tắt** tùy chọn *Center to Origin / Auto-center* để giữ đúng tọa độ đã chuẩn hóa.

---

## 5. Checklist nghiệm thu (Acceptance Criteria)
1. **Tương thích ngược:** Nạp file XML v1 cũ (chỉ có `<Matrix4x4>`) → Tab 1 đọc, map và bake bình thường.
2. **XML v2 từ `addins_ExportPCTransform`:**
   - Parse thành công `<ProjectCoordinates>`, `<InternalMatrix4x4>`, `<SharedMatrix4x4>`, và bỏ qua/tách riêng `<LinkedFile>` không làm nhiễu bảng map Point Cloud.
3. **Kiểm chứng trên dự án Revit có dời Survey Point & xoay True North ($\theta \neq 0^\circ$):**
   - Output từ **Tab 1** mở cùng IFC/NWC (Shared Coordinates) trong Navisworks / Revizto → **khớp 100%**.
   - Output từ **Tab 2** (chế độ `Internal Origin`) mở cùng FBX xuất từ Revit trong 3ds Max / Twinmotion → **khớp 100% quanh `(0, 0, 0)`**.
4. **Cảnh báo Viz:** Nếu cố tình bake ở Tab 2 với tọa độ sau Shift vẫn `> 10,000 m`, UI hiển thị cảnh báo rõ ràng.
5. **An toàn dữ liệu:** File Point Cloud gốc không bao giờ bị sửa đổi hoặc ghi đè.
