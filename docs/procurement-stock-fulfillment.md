# Đáp ứng và chứng từ yêu cầu mua sắm — API và giao diện

Cập nhật 09/12/2026. Backend/API làm nền cho kế hoạch trong `Documents/docs/plan/procurement-task-allocation-and-fulfillment-plan.md`. Phase 2 gộp tạo task/phân công; Phase 3 bổ sung đáp ứng và thiết bị đã nhập; Phase 4 nối tổng quan theo dòng; Phase 5 tạo chứng từ chung từ các dòng được chọn.

## Chia dòng nguyên vẹn và phân công

`POST /api/v1/procurement-requests/{parentCode}/split` — quản lý QTTB.

```json
{
  "requestId": "<uuid>",
  "version": 2,
  "tasks": [
    { "title": "Máy in hành chính", "sourceLineCodes": ["L1", "L2"], "assigneeAccountCode": "NV01" }
  ]
}
```

- Trả 204. Tạo task, phân công và lịch sử trong cùng transaction; một task/người nhận việc sai thì rollback toàn bộ lệnh.
- Yêu cầu mua sắm được chia nhiều lần từ các dòng chưa chia. Mỗi dòng thuộc nguyên vẹn một task, không tách số lượng hoặc chọn lại dòng đã chia, kể cả task đã hủy.
- `assigneeAccountCode` phải là nhân viên đang hoạt động thuộc QTTB. Trường này tùy chọn để tương thích FE cũ; FE mới gửi người được chọn ngay khi chia.
- `canSplit` phản ánh còn dòng chưa chia; `lines[].taskCode` xác định task sở hữu dòng hoặc null nếu chưa chia.
- Phiếu cha còn dòng chưa chia không được tổng hợp thành Completed. Cập nhật/hủy từ nguồn giữ quy tắc đối chiếu/chứng từ đang xử lý.
- Yêu cầu sửa chữa giữ hợp đồng chia toàn bộ phạm vi như trước. API `/assignment` tiếp tục hỗ trợ đổi người phụ trách.

## Lưu lựa chọn đáp ứng

`PUT /api/v1/procurement-requests/{taskCode}/stock-fulfillment` — nhân viên QTTB được giao task; hỗ trợ cả phiếu cũ chưa chia.

```json
{
  "requestId": "<uuid>",
  "version": 3,
  "lines": [
    { "sourceLineCode": "L1", "quantity": 2, "deviceCodes": ["TB01", "TB02"] },
    { "sourceLineCode": "L2", "quantity": 1.25, "deviceCodes": [] }
  ]
}
```

- Trả 204. Gửi đủ mọi dòng thiết bị/vật tư, kể cả chọn 0; không đưa dòng dịch vụ vào kế hoạch.
- Thiết bị: quantity bằng số mã được chọn; mỗi thiết bị chỉ xuất hiện một lần, đúng danh mục, đã nhận, tốt, đang lưu kho QTTB và không bị nghiệp vụ khác giữ.
- Vật tư: chỉ nhập quantity, đúng độ chính xác đơn vị và không vượt lượng có thể cam kết; deviceCodes phải rỗng.
- Đáp ứng cộng Đã nhập không vượt Yêu cầu. Thiết bị mới nhập cho chính task không được chọn lại thành tồn ban đầu.
- Phải có danh mục đã đồng bộ. Đầu vào nguồn nhận `categoryCode` cho thiết bị và `materialCode` cho vật tư; `categoryCode` trên dòng vật tư vẫn được chấp nhận để tương thích.
- Không sửa khi có chứng từ mở hoặc đã thực hiện cấp phát/xuất dùng. Sau phiếu nhập Completed có thể sửa trong giới hạn không làm dư lượng cần mua.
- Chỉ giữ chỗ khi PUT thành công; mở form/checkbox chưa lưu không giữ chỗ.
- Kho đủ nhưng người dùng chọn lấy ít hơn vẫn được theo dõi mua phần còn lại.

### Giao diện chi tiết task — Phase 3

- Task mua sắm dùng bảng **Chọn → Tên thiết bị/vật tư → Yêu cầu → Tồn kho → Đáp ứng → Cần mua mới → Đã nhập**. Các số lượng dùng response `/stock`; Cần mua mới lấy `remainingPurchaseQuantity`, không suy ra từ tồn kho.
- Nhân viên được giao task bấm dấu **+** tại dòng cần chỉnh. Với thiết bị, chọn theo mã/tên/serial, có phân trang và giữ lựa chọn khi đổi trang/từ khóa. Mã đã chọn ở dòng khác không được chọn lại.
- Với vật tư, chỉ nhập lượng đáp ứng. Đọc `decimalPlaces` của danh mục để giới hạn bước nhập và độ chính xác. Giới hạn dùng tổng lượng khả dụng của các dòng cùng danh mục trừ lựa chọn đã lưu ở các dòng khác, đồng thời không vượt tồn và nhu cầu chưa nhập.
- Mỗi lần lưu gửi đủ các dòng thiết bị/vật tư. Dòng khác giữ lựa chọn đã lưu; dòng chưa xác nhận gửi lượng 0. Dòng dịch vụ không tham gia kế hoạch. Mở form hoặc tích chọn chưa giữ chỗ; PUT thành công mới xác nhận và giữ chỗ toàn bộ kế hoạch.
- Chỉ nhân viên được giao được sửa, khi nguồn sẵn sàng và không có chứng từ chặn. Quản lý xem số liệu; tài khoản đơn vị không gọi endpoint tồn kho. Các thao tác lập chứng từ/theo dõi của task cần kế hoạch đã xác nhận.
- Version hoặc tồn thay đổi do thao tác khác: giữ lựa chọn đang nhập để người dùng kiểm tra, khóa lưu, tải lại và yêu cầu đóng/chọn lại. Nếu lưu thành công nhưng tải lại lỗi, không gửi lại lệnh lưu; có nút tải lại dữ liệu. Thử lại cùng lệnh chưa thay đổi giữ `requestId`.
- Bảng **Thiết bị đã nhập** đọc riêng `/received-devices`, hiển thị dòng nguồn, serial, phiếu nhập, ngày nhập và trạng thái giao nhận. Liên kết phiếu nhập theo quyền truy cập màn chứng từ hiện có; thiết bị tồn chọn đáp ứng không xuất hiện trong bảng này.
- Sau lưu hoặc thay đổi chứng từ, làm mới số lượng, danh sách thiết bị đã nhập, bộ chọn thiết bị và lịch sử. Lịch sử lưu đáp ứng hiển thị lượng/mã thiết bị theo dòng. Form nhập thiết bị hiện có lấy `purchaseTargetQuantity` làm giới hạn tổng nhập của dòng, trừ các đợt đã Completed.
- Luồng sửa chữa và phiếu cũ chưa chia giữ giao diện cũ. Các nút lập phiếu từ checkbox và gộp nhiều task triển khai tiếp ở Phase 5.

## Dữ liệu số lượng

`GET /api/v1/procurement-requests/{taskCode}/stock` bổ sung `hasFulfillmentPlan` và các trường trên `lines`/`materialLines`:

| Trường | Ý nghĩa |
| --- | --- |
| `requiredQuantity` | Số lượng yêu cầu của nguyên dòng |
| `stockQuantity` | Tồn khả dụng của danh mục theo cách đọc tồn hiện có |
| `availableQuantity` | Lượng tồn có thể tính cho dòng, tránh đếm trùng giữa các dòng |
| `stockFulfillmentQuantity` | Lượng đã chọn từ tồn ban đầu |
| `selectedDeviceCodes` | Thiết bị được chọn đáp ứng |
| `purchaseTargetQuantity` | Yêu cầu − Đáp ứng |
| `receivedQuantity` | Tổng nhập mới Completed/ghi sổ, đúng task và dòng |
| `remainingPurchaseQuantity` | max(Tổng cần mua − Đã nhập, 0) |

Khi đã xác nhận kế hoạch, `missingQuantity` phản ánh Còn cần mua. Khi chưa xác nhận, `missingQuantity`/`canAllocate` giữ hành vi cũ. Không tự tạo kế hoạch từ lượng tồn cho các yêu cầu cũ.

Chỉ nhập Completed được cộng vào Đã nhập; phiếu nháp/đang duyệt/hủy không được tính. Cấp phát không giảm Đã nhập. Tổng nhập mới của task có kế hoạch không vượt Tổng cần mua; chứng từ mở vẫn được kiểm tra để tránh lập trùng.

Ví dụ: cần 10, lấy tồn 3, mua 7; nhập đợt đầu 4 thì Đã nhập = 4, Còn = 3. Còn = 0 không tự hoàn tất task trước xác nhận giao nhận.

## Chọn thiết bị và giữ chỗ

`GET /api/v1/procurement-requests/{taskCode}/stock-devices?sourceLineCode=L1&search=may&page=1&pageSize=20` — quản lý hoặc nhân viên QTTB có quyền xem task.

Trả page; mỗi item có `deviceCode`, `name`, `serialNumber`, `categoryCode`, `selected`. Tìm theo mã/tên/serial trước phân trang, bao gồm thiết bị dòng hiện tại đang giữ; loại thiết bị của dòng/task khác và thiết bị mới nhập cho task.

Thiết bị dùng operation hold `Procurement` có owner là task, đồng thời lưu dòng sở hữu trong `procurement_stock_reservations`. Inventory transaction, khóa thiết bị và uniqueness DB chống hai task cùng giữ một thiết bị.

- Chặn các luồng mượn, điều chuyển, thu hồi, sửa chữa/bảo trì, đưa vào sử dụng bằng kiểm tra hold. Sửa metadata và cấu hình lịch bảo trì cũng từ chối khi có giữ chỗ Procurement.
- Chỉ cấp phát theo đúng dòng/task tới đúng đơn vị nhận. Chuyển Procurement hold sang Transfer hold trong cùng transaction.
- Khi chính QTTB là đơn vị yêu cầu, cho phép sử dụng nội bộ qua batch gắn đúng task; thao tác sử dụng đơn lẻ không có task vẫn bị chặn.
- Hủy cấp phát liên kết chưa giao khôi phục giữ chỗ cho task; hoàn tất giao nhận tiêu thụ cam kết.
- Hủy nguồn hợp lệ giải phóng cam kết của các task. Cập nhật nguồn sau kế hoạch yêu cầu đối chiếu, không ghi đè lựa chọn.
- Vật tư cam kết theo danh mục trên tổng tồn các vị trí QTTB đang hoạt động, chưa cố định vị trí lấy hàng. Trước ghi sổ xuất hoặc điều chỉnh giảm, bảo vệ tổng lượng cam kết của task khác. Ghi sổ xuất dùng cho task tiêu thụ cam kết; hủy nguồn hợp lệ giải phóng cam kết.

## Tổng quan theo dòng

`GET /api/v1/procurement-requests/task-lines` — quản lý QTTB và nhân viên QTTB trong phạm vi được giao.

- `lineKind`: Equipment/Material.
- `itemSearch`: textbox tìm mô tả, mã/tên danh mục.
- `taskSearch`: textbox tìm tên/mã task.
- `requestSearch`: textbox tìm tên/mã phiếu cha hoặc mã nguồn ngoài.
- Bộ lọc chung: `status`, `requestingDepartmentCode`, `assigneeAccountCode`, `assigned`, `unassigned`, `assignedToMe`, `parentRequestCode`, `search`, `page`, `pageSize`.

Page tính theo **dòng**. Item gồm `task` (tóm tắt/người phụ trách), `parentRequestTitle`, `requestingDepartmentName`, `line`, `stock`. Số liệu dùng cùng phép tính với `/stock`. Quyền và tìm kiếm áp dụng trước count/paging; bộ lọc không mở rộng quyền của nhân viên.

### Giao diện tổng quan task — Phase 4

- Tab **Task xử lý** của QTTB mặc định xem **Mua sắm**, gọi `/task-lines` thay danh sách tóm tắt task. Chọn **Sửa chữa / nâng cấp** tại Loại yêu cầu để dùng danh sách sửa chữa hiện có. Tab phiếu, công cụ giả lập và phạm vi xem task của tài khoản đơn vị giữ API danh sách cũ; tài khoản đơn vị không gọi endpoint `/task-lines` vốn dành cho QTTB.
- Thứ tự cột: checkbox, **Thiết bị/vật tư, Task, Người phụ trách, Đơn vị đề xuất, Trạng thái, Yêu cầu mua sắm, Đã nhập, Còn, Thao tác**. Một task nhiều dòng lặp thông tin task ở các hàng tương ứng; Đã nhập/Còn lấy riêng từ `stock.receivedQuantity`/`stock.remainingPurchaseQuantity` của từng dòng.
- Bộ lọc thiết bị/vật tư có Thiết bị, Vật tư hoặc tất cả. Ba textbox riêng gửi `itemSearch`, `taskSearch`, `requestSearch` đã trim, kết hợp trạng thái, đơn vị đề xuất và người phụ trách/phân công. Không dùng bộ lọc trên một trang dữ liệu đã tải. Đổi bộ lọc quay về trang 1.
- Phân trang 20 **dòng**, tổng số lấy từ `totalCount` của `/task-lines`, không đếm số task khác nhau. Query cache chứa tài khoản, vai trò và toàn bộ tham số; nhân viên tiếp tục gửi `assignedToMe`, backend giới hạn theo người được giao. Chọn chưa phân công sẽ xóa bộ lọc người phụ trách để tránh tham số mâu thuẫn.
- Checkbox nhận diện bằng cặp mã task/mã dòng nguồn, không dùng mã danh mục hoặc chỉ số hàng. Chọn tất cả chỉ áp dụng các dòng đủ điều kiện trên trang. Hiển thị số đã chọn và nút bỏ chọn; **đổi bộ lọc hoặc trang sẽ xóa lựa chọn**, có hướng dẫn trực tiếp trên giao diện. Dòng đóng/cần đối chiếu/không có quyền mở không được chọn; khi version thay đổi hoặc dòng biến mất, lựa chọn cũ không còn được tính.
- Trong lúc tải lại dữ liệu hoặc chờ từ khóa mới, khóa chọn dòng. Có trạng thái đang tải, rỗng, lỗi và nút thử lại. Tên task/nút thao tác mở đúng task; cột yêu cầu mở phiếu cha, theo quyền xem hiện có. Quản lý vẫn đổi phân công qua chi tiết task.
- Các thay đổi ở chi tiết task/chứng từ invalidate thêm `procurement-task-lines` để Đã nhập/Còn và trạng thái tổng quan cập nhật cùng chi tiết. Các nút tạo phiếu từ lựa chọn được bổ sung ở Phase 5.

## Thiết bị đã nhập

`GET /api/v1/procurement-requests/{taskCode}/received-devices` — người có quyền xem task.

Item gồm `sourceLineCode`, `deviceCode`, `name`, `serialNumber`, `receiptCode`, `receiptPath`, `receivedAt`, `allocationStatus` (NotAllocated/AwaitingReceipt/Received).

Chỉ trả thiết bị nhập mới từ phiếu nhập Completed đúng task/dòng, không lẫn thiết bị tồn được chọn. `receiptPath` mở `/receipts?code=...`. Thiết bị vẫn xuất hiện trong lịch sử nhập sau khi cấp phát.

## Lập chứng từ từ các dòng được chọn — Phase 5

Hai màn hình dùng chung nút **Tạo phiếu nhập** và **Tạo phiếu cấp phát**: bảng nhu cầu trong chi tiết task và tổng quan task theo dòng. Các dòng được chọn phải cùng loại Thiết bị/Vật tư và cùng đơn vị nhận. Nhân viên phải đang phụ trách mọi task được chọn, task đã xác nhận kế hoạch đáp ứng và không bị đóng/đối chiếu. Backend đọc lại nguồn để xác minh; không nhận đơn vị nhận hay danh mục do client tự khai.

`POST /api/v1/procurement-requests/documents/preview` nhận:

```json
{
  "kind": "EquipmentReceipt",
  "lines": [
    { "taskCode": "TASK-A", "sourceLineCode": "L1", "version": 4 },
    { "taskCode": "TASK-B", "sourceLineCode": "L1", "version": 7 }
  ]
}
```

Trả đơn vị nhận, cờ sử dụng nội bộ QTTB và từng dòng với version, mô tả, đơn vị tính, `quantityLimit`, danh mục, độ chính xác vật tư, thiết bị/vị trí xuất phù hợp. Xem trước không tạo chứng từ hay giữ chỗ thêm. Các mã `L1` giống nhau vẫn thuộc hai dòng khác nhau vì luôn đi kèm mã task.

`POST /api/v1/procurement-requests/documents` tạo đúng một chứng từ, ví dụ nhập thiết bị chung:

```json
{
  "requestId": "<uuid>",
  "kind": "EquipmentReceipt",
  "reason": "Nhập thiết bị cho các dòng được chọn",
  "supplierCode": "NCC01",
  "deliveryDate": "2026-12-09",
  "deliveryBatch": "1",
  "lines": [
    { "taskCode": "TASK-A", "sourceLineCode": "L1", "version": 4, "quantity": 1,
      "devices": [{ "name": "Máy in A", "serialNumber": "SER-A" }] },
    { "taskCode": "TASK-B", "sourceLineCode": "L1", "version": 7, "quantity": 1,
      "devices": [{ "name": "Máy in B", "serialNumber": "SER-B" }] }
  ]
}
```

Trả `200 { kind, documentCode, path }` để mở màn chứng từ hiện có. `requestId` bắt buộc khác Guid.Empty. Lưu chứng từ, chuyển giữ chỗ, liên kết nguồn, tăng version và lịch sử trong cùng inventory transaction. Gửi lại cùng lệnh/actor trả đúng chứng từ đã tạo; đổi nội dung/actor với cùng mã lệnh trả `IDEMPOTENCY_CONFLICT`. Task thay đổi trả `VERSION_CONFLICT`; không tạo một phần phiếu khi một dòng không hợp lệ.

| `kind` | Nội dung theo dòng | Quy trình sau tạo |
| --- | --- | --- |
| `EquipmentReceipt` | `quantity` nguyên dương, một phần hoặc toàn bộ Còn; `devices` có đúng số phần tử, gồm tên và tùy chọn mã/serial. Mã trống được tự sinh. | Phiếu nhập PendingApproval; quản lý duyệt, nhân viên hoàn tất nhập về QTTB. |
| `MaterialReceipt` | `quantity` dương, không vượt Còn và đúng độ chính xác đơn vị; `devices: []`; tùy chọn `locationCode`, trống dùng kho mặc định QTTB. | Phiếu nhập vật tư Ready; nhân viên ghi sổ. |
| `EquipmentAllocation` | Mỗi dòng cấp đủ số lượng yêu cầu của chính dòng đó; `devices: []`. Backend lấy đúng thiết bị được chọn đáp ứng và thiết bị nhập Completed của dòng. Header cần `responsibleAccountCode` thuộc đơn vị nhận. | Phiếu cấp phát Approved chờ đơn vị nhận xác nhận thực nhận. Nếu QTTB tự yêu cầu, ghi nhận một đợt sử dụng nội bộ, trả loại `InternalUse`. |
| `MaterialIssue` | Mỗi dòng xuất đủ lượng yêu cầu, `devices: []`. Backend chọn các vị trí còn lượng phù hợp sau khi trừ cam kết của các dòng/task khác. | Phiếu xuất dùng Ready; ghi sổ chuyển AwaitingReceipt, đơn vị nhận xác nhận Completed. |

- Header chung có `reason`, tùy chọn `reference`/`notes`. Nhập thiết bị cần nhà cung cấp, ngày/đợt giao; nhập vật tư giữ nhà cung cấp tùy chọn theo API hiện có. Mỗi phiếu thiết bị tối đa 200 thiết bị, mỗi lệnh tối đa 100 dòng nguồn; có thể nhập nhiều đợt.
- Phiếu nhập chỉ giới hạn theo các dòng được chọn. Không tạo thêm phiếu nhập cho dòng có phiếu nhập đang mở; hoàn tất/hủy phiếu trước khi lập đợt tiếp theo. Chỉ chứng từ nhập đã Completed/ghi sổ tăng Đã nhập; phiếu hủy hoặc đang chờ không tăng số này.
- Chi tiết task vẫn có **Theo dõi mua sắm** khi đã xác nhận kế hoạch, còn lượng cần mua và chưa có chứng từ đang xử lý/đã thực hiện. Thao tác này dùng luồng theo dõi hiện có; việc lập phiếu thực hiện qua các dòng được chọn.
- Dòng cấp phát cần đủ lượng đáp ứng + nhập đã hoàn tất, chưa có phiếu cấp phát/xuất dùng đang xử lý hoặc đã thực hiện. Các dòng còn lại của task không cần đủ hàng. Đã cấp dòng A vẫn được nhập/cấp dòng B sau đó, task chỉ hoàn tất khi mọi dòng giao nhận đủ.
- Giữ chỗ thiết bị chuyển từ Procurement sang Transfer trong cùng transaction. Hủy phiếu cấp phát hợp lệ khôi phục giữ chỗ cho từng task/dòng; giao nhận hoàn tất tiêu thụ cam kết. Sử dụng nội bộ QTTB cũng xử lý cả đợt nguyên tử và có lịch sử riêng từng thiết bị.
- Chứng từ chung có một `procurement_document_links` cho mỗi task; bindings thiết bị luôn chứa task + dòng. Dòng vật tư lưu `ProcurementRequestLineId` trỏ đúng dòng nguồn. Truy vấn chứng từ vật tư của task lọc theo ID này, nên không trộn hai dòng cùng mã `L1`. Header `ProcurementRequestId` giữ một nguồn đại diện để tương thích; kiểm tra quyền, ghi sổ, giao nhận và cập nhật task phải xét toàn bộ liên kết/dòng nguồn.
- Các lần cấp phát riêng của một task được tổng hợp theo lượng trên từng dòng, không dùng một phiếu bất kỳ để đánh dấu cả task đã nhận đủ. Xác nhận thực nhận thiết bị trong task xử lý từng phiếu chờ; phiếu chung hoàn tất sẽ cập nhật mọi task liên quan. Cấp phát không làm giảm Đã nhập.
- Phiếu đã liên kết nguồn không sửa lại nội dung trực tiếp. Hủy phiếu chưa thực hiện rồi lập bản thay thế để bảo toàn phạm vi; phiếu đã ghi sổ/giao nhận tiếp tục quy trình hoàn trả/điều chỉnh hiện có.
- Sau tạo thành công, frontend mở chứng từ và làm mới chi tiết/tổng quan/tồn/thiết bị đã nhập/lịch sử. Không tự gửi lại lệnh tạo khi tải lại lỗi. Bản xem trước dừng refetch khi bắt đầu tạo để không kiểm tra lại version cũ sau khi lệnh đã thành công.

Các lỗi thường gặp: `SOURCE_REQUEST_NOT_READY`, `SOURCE_RECEIPT_NOT_COMPLETED`, `SOURCE_DOCUMENT_ALREADY_EXISTS`, `SOURCE_STOCK_INSUFFICIENT`, `SOURCE_STOCK_CHANGED`, `MATERIAL_STOCK_RESERVED`, `DEVICE_BUSY`, `VERSION_CONFLICT`, `IDEMPOTENCY_CONFLICT` và validation khi khác loại/đơn vị hoặc vượt số lượng.

## Version, chống lặp và lỗi

Split/stock-fulfillment nhận requestId khác Guid.Empty, version, command hash và actor. Gửi lại đúng lệnh/actor trả thành công mà không nhân đôi; cùng requestId khác nội dung/actor trả 409 IDEMPOTENCY_CONFLICT. Version cũ trả 409 VERSION_CONFLICT.

Các lỗi khác: SOURCE_LINE_ALREADY_ASSIGNED, DEVICE_BUSY, MATERIAL_STOCK_RESERVED, SOURCE_FULFILLMENT_IN_USE, SOURCE_CATALOG_REQUIRED. Phân quyền dùng 403/404 như luồng yêu cầu hiện có.

## Schema và dữ liệu cũ

Migration `20261209073151_ProcurementStockFulfillment` thêm thời điểm xác nhận kế hoạch, lượng đáp ứng, bảng cam kết và tham chiếu dòng yêu cầu ở chứng từ vật tư. Backfill dòng task về dòng cha và dòng chứng từ vật tư về dòng yêu cầu khi có tham chiếu hợp lệ; không suy ra lượng chọn kho hoặc tạo hold cho dữ liệu cũ.

Uniqueness liên kết chứng từ là `(kind, document_code, request_id)`, phục vụ phiếu nhiều task ở Phase 5. Các bước cấp quyền/đồng bộ trạng thái kiểm tra mọi liên kết, không chỉ liên kết đầu tiên. Phase 5 dùng schema Phase 1, không thêm migration.

Không hạ migration tùy tiện sau khi đã dùng kế hoạch hoặc chứng từ nhiều task: downgrade mất kế hoạch và index cũ không chấp nhận phiếu nhiều task. Khôi phục bằng bản sao trước nâng cấp khi cần.

## Kiểm thử và nghiệm thu — Phase 6

Ma trận tình huống, hướng dẫn chạy API/Chromium trên database riêng và checklist nghiệm thu trực tiếp: [procurement-acceptance.md](procurement-acceptance.md). Frontend có lệnh `npm run test:e2e:procurement` để chạy các luồng mua sắm với API thật và PostgreSQL của cụm `csvc`.
