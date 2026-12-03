# Phân công xử lý yêu cầu PMMS

Yêu cầu mua sắm/sửa chữa được lập tại PMMS. PMQTTB kế thừa yêu cầu để theo dõi và giao nhân viên QTTB xử lý. Hiện nguồn PMMS vẫn là giả lập, chưa có API thật.

## Phiếu yêu cầu và task xử lý (cập nhật 02/12/2026)

Trang `/requests` có hai tab **Phiếu yêu cầu** và **Task xử lý**. Phiếu nhận từ nguồn có nhiều dòng thiết bị/vật tư. Quản lý mở phiếu mới, chọn **Chia task**, đặt tên và gom các nhóm vào task. **Một task có thể có nhiều nhóm thiết bị/vật tư**; mỗi dòng nguồn thuộc đúng một task. Phải xếp đủ toàn bộ nội dung phiếu trước khi lưu. Sau khi lưu, mở từng task để phân công; một nhân viên có thể phụ trách nhiều task.

Phiếu cha hiển thị tổng số task, số task đã giao/tổng số và số task hoàn thành/tổng số. Số task hủy hiển thị riêng. Trạng thái phiếu được tổng hợp khi đọc: mới tiếp nhận khi các task chưa bắt đầu, đang xử lý khi đã giao hoặc đang thực hiện, hoàn tất khi tất cả task đều hoàn tất, đã hủy khi toàn bộ task hủy. Task hoàn thành không đồng nghĩa kết quả thành công; xem kết quả trong từng task.

Quản lý xem nội dung, phân công và theo dõi task. **Phương án thực hiện chỉ hiển thị cho nhân viên QTTB được giao**, áp dụng giống nhau cho một hoặc nhiều dòng thiết bị/vật tư. Không hiển thị bộ chọn trạng thái, nút lưu tiến độ hoặc nút hoàn tất/kết thúc thủ công cho cả quản lý lẫn nhân viên.

Trạng thái cập nhật từ chứng từ và nghiệm thu. Task vật tư theo các mốc của thiết bị. Nếu thiếu tồn, đưa vào theo dõi mua sắm rồi lập và ghi sổ phiếu nhập kho vật tư để chuyển sang chờ bàn giao. Dùng phiếu xuất dùng để cấp phát, sau đó đơn vị nhận xác nhận đã nhận đủ để hệ thống hoàn tất task. Task hỗn hợp chỉ hoàn tất khi đủ cả thiết bị và vật tư. Sửa chữa/dịch vụ có nghiệm thu tự hoàn tất khi đơn vị chấp nhận đủ kết quả; ghi nhận kết quả không đạt vẫn phải tuân thủ bước nghiệm thu. API `/status` từ chối đổi trạng thái thủ công; `/complete` chỉ nhận lần gọi lại khi task đã được luồng nghiệp vụ tự hoàn tất.

Kiểm tra tồn vật tư giữ nguyên số lượng thập phân theo đơn vị tính và chia sẻ số tồn giữa các dòng cùng vật tư. Hệ thống nhận diện vật tư từ tên/mã và đơn vị trùng khớp duy nhất trong danh mục, hoặc từ phiếu nhập đã ghi sổ. Nếu chưa xác định được mã duy nhất, nhân viên chọn vật tư trên phiếu xuất dùng; backend kiểm tra đủ toàn bộ tồn trước khi lưu và kiểm tra lại khi ghi sổ. Với task hỗn hợp, phần thiết bị và vật tư kiểm tra tồn riêng, dùng chứng từ tương ứng, rồi xác nhận thực nhận cùng nhau từ phiếu xuất dùng. Phiếu xuất dùng liên kết yêu cầu sau khi ghi sổ vẫn chờ xác nhận của đơn vị nhận; chỉ xác nhận mới hoàn tất task.

Cột **Sẵn sàng trong kho** hiển thị toàn bộ tồn khả dụng của danh mục thiết bị hoặc vật tư tương ứng (`stockQuantity`), không giới hạn theo số cần cấp. Ví dụ cần 1 máy in và kho đang sẵn sàng 3 máy thì hiển thị 3. Số **Còn thiếu** và khả năng cấp phát vẫn tính chung các dòng để tránh sử dụng cùng một số tồn nhiều lần; `availableQuantity` giữ số được tính cho riêng dòng đó.

Mỗi task dùng luồng xử lý yêu cầu hiện có: kiểm tra tồn, theo dõi mua, nhập kho, cấp phát, xác nhận thực nhận; sửa chữa, chứng từ vật tư và nghiệm thu theo nghiệp vụ tương ứng. Tất cả chứng từ phải dùng **mã task** trong `sourceRequestCode` hoặc `requestCode`, chỉ bao phủ các dòng thuộc task đó. Phiếu đã chia không được phân công hoặc thực hiện trực tiếp. Nhân viên chỉ mở chi tiết và xử lý task được giao cho mình; tab phiếu chỉ hiện các phiếu có task của họ. Bảng **Các task của phiếu** hiển thị đủ tóm tắt mọi task của phiếu, kể cả task chưa giao hoặc giao người khác, không phụ thuộc phân trang danh sách. Trường `canViewDetail` quyết định hiển thị nút mở từng task. Quản lý và đơn vị đề xuất xem theo quyền hiện hành.

Chỉ chia phiếu ở trạng thái mới tiếp nhận, đã ánh xạ, không cần đối chiếu và chưa có chứng từ mở/đã thực hiện. Phiếu cũ đang xử lý tiếp tục quy trình hiện tại để giữ lịch sử. Sau khi chia, cập nhật nguồn được giữ để quản lý đối chiếu, tạm dừng các task chưa đóng; quyết định giữ phạm vi hiện tại mở lại các task đó. Hủy từ nguồn chỉ áp dụng khi chưa có chứng từ mở/đã thực hiện hoặc task hoàn thành, và đồng thời hủy các task con.

API bổ sung:

- `POST /api/v1/procurement-requests/{code}/split`: quản lý gửi `requestId`, `version`, `tasks: [{ title, sourceLineCodes: ["L1", "L2"] }]`. Có kiểm tra phiên bản, chống lặp lệnh và ghi lịch sử. Mỗi task được giao người bằng API `/assignment` hiện có với mã task.
- `GET /api/v1/procurement-requests`: chỉ phiếu cha; mỗi dòng có `totalTasks`, `assignedTasks`, `completedTasks`, `cancelledTasks`.
- `GET /api/v1/procurement-requests?tasksOnly=true`: danh sách task, có lọc `parentRequestCode`, `assigneeAccountCode`, phân công, trạng thái và phân trang. Bộ lọc người phụ trách kết hợp với giới hạn truy cập của tài khoản; nhân viên không thể dùng bộ lọc để xem task người khác. `parentRequestCode` trên task trỏ về phiếu nguồn.
- `GET /api/v1/procurement-requests/task-assignees`: người phụ trách có task trong phạm vi được xem của tài khoản, dùng cho bộ lọc tab Task.
- Chi tiết phiếu bổ sung `canSplit` và `tasks`; chi tiết task giữ các trường và API thực hiện hiện có. Báo cáo tải công việc đếm task và phiếu cũ chưa chia, không đếm đôi phiếu cha đã chia.

Migration `20261202084253_ProcurementRequestTasks` thêm liên kết cha/con; không đổi chứng từ cũ. Không hạ migration sau khi đã có task vì sẽ mất phạm vi xử lý; khi cần quay lại phải khôi phục bản sao trước nâng cấp.

Các phần bên dưới mô tả quy trình thực hiện **trong mỗi task**, hoặc phiếu cũ chưa chia.

## Cấp phát từ kho hoặc theo dõi mua sắm thiết bị

Sau khi được phân công, nhân viên xử lý yêu cầu mua sắm thiết bị theo hai lựa chọn:

1. **Cấp phát từ kho:** hệ thống kiểm tra toàn bộ số lượng theo từng dòng. Các dòng cùng danh mục dùng chung số tồn, không tính một thiết bị nhiều lần. Chỉ tính thiết bị đã tiếp nhận, tình trạng tốt, đang lưu kho tại QTTB và không bị giữ chỗ. Chỉ mở tạo cấp phát khi đủ toàn bộ; chứng từ vẫn bắt buộc chọn đủ mọi dòng và backend kiểm tra lại thiết bị khi lưu.
2. **Theo dõi yêu cầu mua sắm:** dùng khi thiếu tồn. Bấm nút sẽ hỏi “Đưa phiếu yêu cầu mua sắm này vào danh sách theo dõi?”. Hủy hộp xác nhận không thay đổi dữ liệu; xác nhận mới lưu trạng thái `TrackingPurchase` (**Đang theo dõi**) và lịch sử. Không tạo phiếu nhập hoặc biến động kho ở bước này.

Việc mua hàng thực hiện bên ngoài PMQTTB. Khi hàng được giao tới, bấm **Lập phiếu nhập** trong yêu cầu đang theo dõi để mở cùng form đầy đủ của trang Phiếu nhập: nhà cung cấp, đơn vị vận chuyển, mã yêu cầu, ngày/đợt giao, hóa đơn, thiết bị và ghi chú. Phiếu nhập liên kết yêu cầu chỉ được tạo sau khi đã xác nhận theo dõi. Phiếu nhập hiện có tiếp tục được duyệt và hoàn tất theo luồng của trang Phiếu nhập.

Yêu cầu mua sắm thiết bị có sáu trạng thái hiển thị: **Mới tiếp nhận**, **Đang theo dõi**, **Chờ bàn giao**, **Chờ xác nhận thực nhận**, **Hoàn tất**, **Đã hủy**. Trạng thái được cập nhật từ chứng từ, không đổi thủ công.

- **Đủ tồn:** Mới tiếp nhận → lưu phiếu cấp phát đầy đủ → Chờ xác nhận thực nhận → đơn vị yêu cầu xác nhận thiết bị đã đến phòng → Hoàn tất.
- **Thiếu tồn:** Mới tiếp nhận → xác nhận theo dõi → Đang theo dõi → hoàn tất tiếp nhận hàng vào kho QTTB → Chờ bàn giao → lập phiếu cấp phát đầy đủ → Chờ xác nhận thực nhận → đơn vị xác nhận đã nhận đủ tại phòng → Hoàn tất.

Nút **Lập phiếu cấp phát** mở chính form đầy đủ của trang Điều chuyển, điền sẵn bên giao là QTTB, bên nhận là đơn vị đề xuất, lý do và ghi chú. Người dùng chọn người chịu trách nhiệm tại bên nhận và đủ thiết bị cho từng dòng; không được đổi hai đơn vị hoặc cấp phát một phần. Phiếu cấp phát từ yêu cầu giữ chỗ toàn bộ thiết bị ngay khi lưu, không thay đổi đơn vị đang giữ cho tới khi bên nhận xác nhận thực nhận. Luồng này không yêu cầu một bước đồng ý tiếp nhận trước khi thiết bị được giao.

Đơn vị yêu cầu dùng **Xác nhận thực nhận**, kiểm tra tình trạng từng thiết bị và đánh dấu đã nhận đủ tại phòng. Backend kiểm tra quyền đơn vị nhận và toàn bộ các dòng. Xác nhận đồng thời hoàn tất phiếu cấp phát và yêu cầu trong một giao dịch; không có bước QTTB bấm hoàn tất yêu cầu sau đó. Chứng từ sửa chữa/dịch vụ và việc bàn giao hỗn hợp thiết bị–vật tư tiếp tục dùng các kiểm tra riêng tương ứng.

API bổ sung: `GET /api/v1/procurement-requests/{code}/stock` trả khả năng cấp phát và số cần/có/thiếu cho từng dòng; `POST /api/v1/procurement-requests/{code}/track-purchase` nhận `requestId`, `version`, chỉ cho nhân viên đang được giao xác nhận. `POST /api/v1/procurement-requests/{code}/receive` dành cho đơn vị nhận, có `requestId`, `version`, `receivedInFull` và đầy đủ `items` (mã thiết bị, tình trạng, ghi chú).

Migration dữ liệu `20261127020000_PurchaseRequestLifecycle` chuyển các yêu cầu mua sắm thiết bị chưa đóng sang trạng thái đúng theo phiếu nhập/cấp phát thực tế. Không thêm cột, không đổi quyền giữ thiết bị và không mở lại các yêu cầu đã hoàn tất hoặc hủy. Lịch sử chuyển trạng thái được lưu lại.

## Cách giao nhân viên

1. Đăng nhập bằng tài khoản **Trưởng phòng QTTB** (`QTTB_MANAGER`).
2. Mở **Yêu cầu PMMS**, chọn **Phân công** trong cột **Người phụ trách**. Trang cuộn đến chi tiết yêu cầu.
3. Trong **Nhân viên phụ trách yêu cầu**, chọn nhân viên từ danh sách **Nhân viên QTTB**, rồi bấm **Lưu phân công**.
4. Khi đổi hoặc gỡ người phụ trách, nhập lý do. Yêu cầu đã kết thúc không đổi phân công.

Tài khoản Nhân viên QTTB chỉ thấy yêu cầu/task hiện được giao cho mình, không thấy việc chưa phân công hoặc giao người khác. Quy tắc này áp dụng cả danh sách, tìm kiếm, phân trang, chi tiết và lịch sử; mở trực tiếp mã yêu cầu không được giao trả về 404. Khi đổi hoặc gỡ phân công, người cũ không còn quyền xem task. Nhân viên không tự nhận việc; quản lý xem toàn bộ để giao việc. Đơn vị đề xuất vẫn xem yêu cầu thuộc đơn vị mình để xác nhận kết quả.

Danh sách chọn người chỉ có nhân viên QTTB thuộc phòng QTTB đã cấu hình và tài khoản không bị khóa. Nếu danh sách trống, quản lý kiểm tra tài khoản/phòng ban; nếu tải lỗi, dùng nút tải lại danh sách.

Nếu vừa cập nhật phần mềm, tải lại trang. Giao diện mới cần API và migration `SourceRequestAssignments`; chạy API cũ sẽ thiếu thông tin phân công.

Màn yêu cầu chỉ hiển thị thông tin nghiệp vụ chính. Danh sách ẩn mã nguồn và phiên bản PMMS; chi tiết ẩn mã nội bộ, mã dòng và thông tin giao việc kỹ thuật. Lịch sử, thông tin bổ sung và liên kết thiết bị/vật tư trong chứng từ được thu gọn để mở khi cần; các trường bổ sung trống không hiển thị.

## Phạm vi liên kết

- Yêu cầu mới mặc định chưa phân công. Một phiếu nguồn có thể chia nhiều task; mỗi task có định danh riêng và dùng lại luồng thực hiện hiện có. Gửi lại sự kiện/lệnh không tạo task trùng. Không khôi phục bảng task cũ đã nghỉ sử dụng.
- Trưởng phòng giao/đổi/gỡ người phụ trách; thay đổi có phiên bản, định danh lệnh chống lặp và lịch sử trước–sau.
- Chỉ nhân viên hiện được giao thực hiện yêu cầu và các chứng từ liên quan: nhập, cấp phát, sử dụng tại QTTB, vật tư, sửa chữa, xuất/nhận lại và can thiệp. Đổi phân công không đổi người đã thực hiện trong lịch sử.
- Quyền duyệt của quản lý và quyền xác nhận thực nhận/nghiệm thu của đơn vị được giữ riêng.
- Nhập hàng về QTTB trước, sau đó cấp phát riêng; hệ thống tự hoàn tất yêu cầu khi đủ toàn bộ kết quả và các xác nhận theo nghiệp vụ.
- **Lập phiếu nhập** sau khi xác nhận theo dõi mở ngay form Phiếu nhập dùng chung trong màn yêu cầu. Mã yêu cầu, đơn vị đề xuất và các dòng thiết bị được kế thừa; có thể chọn thiết bị đã khai báo hoặc thêm thiết bị mới, ghi vận chuyển/hóa đơn và in mã vạch sau khi lưu. Mỗi dòng giữ liên kết nguồn riêng, kể cả khi cùng loại thiết bị; số nhập không vượt số lượng yêu cầu. Lưu phiếu chưa làm tăng tồn, vẫn cần duyệt và hoàn tất tiếp nhận.
- Sửa chữa bắt đầu bằng **Bắt đầu xử lý sửa chữa** ngay trên yêu cầu nguồn. Thiết bị, nội dung và báo hỏng được kế thừa; tạo bản ghi thực hiện đang xử lý, không lập/duyệt thêm yêu cầu sửa chữa cục bộ. Giữ nguyên các phiếu và lịch sử cũ.
- Chuyên dụng là phân loại chuyên môn/phối hợp. Chọn tại chỗ hoặc đưa thiết bị ra ngoài theo thực tế; không ép chuyên dụng thành xuất ngoài hoặc bắt lý do ngoại lệ chỉ vì xử lý tại chỗ.
- Tổng hợp tại trang yêu cầu thống kê theo người phụ trách hiện tại: chưa kết thúc, đang chờ, hoàn tất, đã hủy. Nhóm đang chờ nằm trong nhóm chưa kết thúc.

Phân công cho nghiệp vụ nội bộ không gắn yêu cầu PMMS và báo cáo toàn bộ nghiệp vụ vẫn thuộc phần phối hợp module chung của team ở CV-11. Không tạo yêu cầu PMMS giả cho các nghiệp vụ này.

## API liên quan

| API | Quyền / tác dụng |
| --- | --- |
| `GET /api/v1/procurement-requests/assignees` | Quản lý: nhân viên đủ điều kiện |
| `POST /api/v1/procurement-requests/{code}/assignment` | Quản lý: `requestId`, `version`, `assigneeAccountCode`, `reason` |
| `GET /api/v1/procurement-requests?assignedToMe=true` | Việc giao cho tài khoản hiện tại |
| `GET /api/v1/procurement-requests?unassigned=true` | Yêu cầu chưa phân công |
| `POST /api/v1/procurement-requests/{code}/start-repair` | Nhân viên được giao: bắt đầu thực hiện các dòng thiết bị nguồn |
| `GET /api/v1/procurement-requests/workload` | Quản lý: tổng hợp yêu cầu theo người phụ trách |

Màn tác nghiệp `/requests` không tạo/cập nhật/hủy yêu cầu nguồn. Công cụ giả lập `/pmms-simulator` tách riêng và chỉ dành cho quản lý, được chặn quyền ở cả API; phải thông báo trước khi chạy giả lập.

## Kiểm chứng và triển khai local

- 40 test backend liên quan đạt: phân công/quyền, đổi người, nhận hàng, vật tư, yêu cầu nguồn, sửa chữa và báo hỏng; 74 test giao diện đạt. Build backend/frontend đạt, lint frontend không lỗi.
- Trình duyệt với API thật trong database test riêng xác nhận mở form nhập dùng chung từ yêu cầu, điền sẵn thông tin nguồn, nhập cả thiết bị đã khai báo và thiết bị mới, lưu đúng liên kết, in mã vạch và đóng form để quay lại yêu cầu.
- Trình duyệt/API đạt thao tác phân công từ danh sách và năm nhánh: mua từ tồn, mua phần thiếu, mua chuyên dụng, sửa thông dụng, sửa chuyên dụng tại chỗ; kiểm tra kết quả/nghiệm thu, đóng yêu cầu và báo cáo nhân viên.
- PMMS giả lập chỉ chạy trong database test riêng; không seed dữ liệu vào database local đang sử dụng.
- Đã sao lưu, restore/nâng cấp trên bản sao và áp migration local; dữ liệu cũ trong 81 bảng được giữ nguyên. API local đã khởi động lại và live/ready đạt.
- Kiểm tra API/trình duyệt bổ sung đạt: nhân viên chỉ thấy task được giao, không vượt giới hạn qua bộ lọc/mã yêu cầu/lịch sử, đổi/gỡ phân công thu hồi quyền xem. Bản sửa này không đổi schema hoặc tạo dữ liệu mẫu.
- Các kết quả trên nằm trong phạm vi yêu cầu PMMS; không thay cho nghiệm thu API PMMS thật hoặc module phân công chung của team.
