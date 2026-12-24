# Phạm vi trang Lịch sử

Trang Lịch sử tập hợp nhật ký nghiệp vụ đã lưu trong cơ sở dữ liệu. Các thao tác chỉ đọc (tìm kiếm, mở popup, phân trang, xem thống kê) không tạo nhật ký thay đổi. Việc ghi nhận lỗi/từ chối theo các sự kiện audit mà từng nghiệp vụ thực sự lưu; không suy diễn lỗi từ trạng thái hiện tại.

| Nhóm | Tab | Nguồn dữ liệu |
| --- | --- | --- |
| Thiết bị & kho | Thiết bị | DeviceHistory, cùng timeline thiết bị hiện có |
| Thiết bị & kho | Nhập kho | DeviceReceiptHistory, kể cả phiếu chưa có thiết bị được nhập thành công |
| Thiết bị & kho | Xuất kho / Nhập lại | ExportHistory / ExportReturnHistory |
| Thiết bị & kho | Mượn trả / Luân chuyển, cấp phát, thu hồi | DeviceLoanHistory / DeviceTransferHistory |
| Thiết bị & kho | Thanh lý | Toàn bộ DeviceDisposalEvent, không chỉ kết quả thanh lý thành công |
| Mua sắm | Yêu cầu / Task | ProcurementRequestEvent, tách theo ParentRequestId và RequestType |
| Sửa chữa & bảo trì | Yêu cầu / Task sửa chữa | DeviceHistory với REPAIR_REQUEST_* / REPAIR_TASK_* |
| Sửa chữa & bảo trì | Yêu cầu / Task sửa chữa từ nguồn | ProcurementRequestEvent loại Repair |
| Sửa chữa & bảo trì | Báo hỏng và minh chứng | DamageReportHistory |
| Sửa chữa & bảo trì | Phiếu sửa chữa / Phiếu bảo trì | ServiceOrderHistory, phân loại bằng OrderType |
| Sửa chữa & bảo trì | Lịch bảo trì / Kiểm tra sau sửa chữa | DeviceHistory MAINTENANCE_* / DamageSessionInspection |
| Vật tư | Nhập, xuất, điều chỉnh, trả, thu hồi, chuyển kho | MaterialDocumentHistory |
| Vật tư | Vật tư, đơn vị tính, kho, vị trí | MaterialCatalogHistory |
| Vật tư | Can thiệp thiết bị / Sử dụng vật tư | EquipmentChange / MaterialWorkUse; các bản điều chỉnh giữ liên kết bản gốc |
| Kiểm kê | Phiếu và kế hoạch / Kết quả, điều chỉnh | InventoryHistory / InventoryItemHistory |
| Kiểm kê | Thông báo / Cấu hình thông báo | InventoryNotification.ReadAt / InventoryNoticePolicyHistory |
| Hệ thống & danh mục | Tài khoản, phiên đăng nhập, phòng ban, khu vực | AccountHistory, AuthHistory, DepartmentHistory, AreaHistory |
| Hệ thống & danh mục | Danh mục thiết bị, hãng, nhà cung cấp | CategoryHistory, ManufacturerHistory, SupplierHistory |
| Hệ thống & danh mục | Phòng QTTB cấu hình | EquipmentSettingsHistory |

Các nguồn trên cung cấp danh sách, chi tiết và bộ lọc thao tác trên máy chủ trước khi đếm/phân trang. Những tab nghiệp vụ mới lấy danh sách mã thao tác trực tiếp từ nguồn lịch sử, nên sự kiện mới đã lưu vẫn xuất hiện khi chưa có nhãn dịch riêng.

Yêu cầu sửa chữa trước đây chưa có audit riêng cho tạo/đóng yêu cầu, phân công và lập phiếu xử lý task. Những thao tác này nay ghi DeviceHistory trong cùng giao dịch; mỗi thiết bị trong một lệnh hàng loạt có action key riêng để phù hợp ràng buộc duy nhất của bảng. Trang lịch sử nhóm chúng lại theo tên thao tác.

Không tạo sự kiện thay thế cho quá khứ: thao tác trước thời điểm bổ sung audit mà chưa từng được ghi sẽ không có lịch sử chi tiết. Không sửa hoặc nhân đôi các sự kiện nghiệp vụ hiện có.

Quyền truy cập: trang dành cho nhân sự QTTB; trưởng phòng xem toàn bộ nghiệp vụ, nhân viên chỉ xem các thao tác của chính mình tại những tab nghiệp vụ mới. Cấu hình hệ thống và cấu hình thông báo kiểm kê dành cho trưởng phòng. Các phiếu dịch vụ riêng tư chỉ hiển thị cho người tạo; danh sách, chi tiết và danh sách thao tác dùng chung điều kiện quyền xem. Quyền của các nguồn lịch sử hệ thống/danh mục cũ được giữ nguyên.

Thay đổi này dùng các bảng hiện có và không yêu cầu migration.
