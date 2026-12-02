# Đồng bộ API và database Docker local

## Cập nhật phiếu yêu cầu / task — 02/12/2026

API Docker local đã đồng bộ với source và migration `20261202084253_ProcurementRequestTasks`. Khi đồng bộ cũng áp dụng bốn migration đã có trong source nhưng còn thiếu ở local: `DeviceDamageSessions`, `CloseResolvedDamageSessionsFromRepairResults`, `ExportSlipsWithoutApproval`, `RequireReturnBeforeServiceResults`. Đã restore backup vào database riêng `csvc_tasks_upgrade_20261202`, diễn tập nâng cấp thành công rồi mới áp dụng vào local chính. Health `/health/live` và `/health/ready` đều HTTP 200, Healthy.

Sao lưu cuối trước nâng cấp: `%LOCALAPPDATA%/CSVC/backups/before-request-tasks-final-20261202.dump`; bản ứng dụng trước nâng cấp nằm ở thư mục `before-request-tasks-api-20261202` cùng nơi. Đối chiếu giữ nguyên số bản ghi ở 10 bảng: yêu cầu, dòng yêu cầu, liên kết chứng từ, lịch sử yêu cầu, tài khoản, thiết bị, phiếu nhập thiết bị, phiếu dịch vụ, chứng từ vật tư và điều chuyển. Không chạy seed/giả lập trên database local chính.

FE build và lint đạt; 124 kiểm tra FE đạt. Các kiểm tra API về task, phân công, mua sắm và hoàn thành đã chạy trên database test riêng; gồm task có nhiều nhóm, cùng người phụ trách nhiều task, nhiều người phụ trách các task khác nhau, bàn giao chung thiết bị/vật tư, đối chiếu cập nhật nguồn và hủy task. Hướng dẫn tại [phân công yêu cầu và task](source-request-assignment.md).

## Trạng thái hiện tại sau CV-02–CV-05

API tại `http://localhost:8080` đã nâng cấp thêm `DevicePackagesReadOnlyReferences` và `ProcurementFulfillmentAcceptance`; live/ready đạt và không còn migration nguồn chờ áp dụng. Đã backup mới, diễn tập restore/nâng cấp trên bản sao, đối chiếu số bản ghi và định danh trước/sau. Không chạy PMMS giả lập trên database local chính.

CV-02 áp chính sách mới: tham chiếu cũ chỉ đọc và xử lý thiết bị độc lập. CV-04 thêm bằng chứng dịch vụ, nghiệm thu và lý do xử lý chuyên dụng. Đây là thay đổi trong phạm vi chủ project giao tiếp tục triển khai; không khôi phục module phân công cũ hoặc sửa module kiểm kê của đồng đội. Chi tiết/bản sao tại [biên bản CV-02–CV-05](cv02-05-validation.md).

## Mốc CV-01 — giữ để đối chiếu

API local chạy tại `http://localhost:8080`, live/ready đạt; database không còn migration nguồn chờ áp dụng. Đã áp `MaterialInventory`, `EquipmentInventoryGroup19`, `ReadableBusinessCodes`, `RemoveStaffAssignments`, `AlignProcurementCatalogReferences` và `ReconcileLegacyComponentGuards` sau khi backup, diễn tập trên bản sao và được chủ project xác nhận.

Dữ liệu thiết bị/chứng từ giữ nguyên; phân công cũ được lưu ở `retired_assignment_context`. Hai guard của stash cũ đã được gỡ để schema khớp hành vi của code đã pull, vẫn giữ tham chiếu/lịch sử migration. Không chạy PMMS giả lập trên database chính. Kết quả test, bản sao và giới hạn phục hồi tại [báo cáo CV-01](cv01-validation.md).

## Ghi nhận trước CV-01 — chỉ tham khảo lịch sử

Ở thời điểm ghi nhận cũ dưới đây, module phân công đã gỡ khỏi source nhưng `RemoveStaffAssignments` chưa được áp vào local. Trạng thái này đã được thay thế bằng kết quả CV-01 bên trên.

Lỗi 500 khi đọc phiếu nhập/yêu cầu PMMS xuất phát từ API mới chạy trên schema cũ: thiếu `device_receipts.receiving_department_id` và các bảng yêu cầu/công việc. Không phải lỗi dữ liệu nhập trên giao diện.

Đã sao lưu PostgreSQL bằng `pg_dump -Fc`, kiểm tra danh mục backup bằng `pg_restore -l` và lưu bản sao ngoài repository trong `%LOCALAPPDATA%/CSVC/backups`.

Đã build lại image `csvc-api:local`, dừng API, chạy migration một lần rồi khởi động lại API. Bốn migration đã áp dụng trên môi trường local:

- `RetireDeviceComponentRelationships`
- `ReceiptEquipmentCustody`
- `SimulatedPmmsRequests`
- `QttbWorkTasks`

Kiểm tra sau cập nhật bằng đăng nhập hiện có: health live/ready, danh sách phiếu nhập, yêu cầu PMMS, việc của nhân viên, danh sách và báo cáo công việc của quản lý đều trả HTTP 200. Phiếu nhập cũ vẫn đọc được. Không chạy seed hoặc gửi sự kiện PMMS giả lập; các phiên đăng nhập kiểm tra đã được đăng xuất.



Khi cập nhật những lần sau, triển khai schema và image API cùng phiên bản theo [hướng dẫn triển khai](device-workflows-release.md). API không tự áp dụng migration khi khởi động bình thường. Trạng thái trong tài liệu này áp dụng cho Docker local.
