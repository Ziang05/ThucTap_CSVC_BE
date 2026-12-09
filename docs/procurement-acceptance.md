# Kiểm thử và nghiệm thu luồng mua sắm

Phạm vi: Phase 1–6 của kế hoạch chia task, đáp ứng từ kho và lập phiếu chung. Kiểm thử tự động không thay thế xác nhận nghiệm thu trực tiếp của người dùng.

## Môi trường và cách chạy lại

- Backend cần SDK được ghim trong `global.json`; chạy `dotnet restore CSVC.sln` và `dotnet build CSVC.sln --no-restore` trước khi kiểm thử.
- Các container `csvc-api-1`, `csvc-postgres-1` đang chạy. Mỗi fixture tự tạo database riêng trên PostgreSQL thật rồi xóa khi kết thúc; không seed tài khoản, phiếu hay chứng từ vào database ứng dụng `csvc`.
- Bộ API nhận `CSVC_POSTGRES_TEST_CONNECTION`, là kết nối quản trị tới database `postgres` có quyền tạo/xóa database kiểm thử. Không ghi giá trị này vào repository hoặc báo cáo. Chạy `dotnet test CSVC.sln --no-build --filter "Category!=BrowserHost"`.
- `tests/CSVC.API.Tests/xunit.runner.json` giới hạn 4 nhóm chạy song song để giảm áp lực migration/kết nối PostgreSQL. Chưa cấu hình PostgreSQL sẽ khiến các fact PostgreSQL skip; một lượt nghiệm thu chỉ hợp lệ khi không skip các ca nghiệp vụ.
- Trong frontend chạy `npm ci`, `npx playwright install chromium`, sau đó `npm run test:e2e:procurement`. Có thể đặt `CSVC_BACKEND_DIR` nếu hai repository không nằm cạnh nhau và `CSVC_DOTNET` nếu dùng SDK cài riêng.
- Runner trình duyệt tự đọc cấu hình kết nối từ container `csvc-api-1` và cổng của `csvc-postgres-1`, không in mật khẩu. Nếu đã đặt `CSVC_POSTGRES_TEST_CONNECTION` thì ưu tiên giá trị đó. Tạo fixture Kestrel cục bộ tại `localhost:18086`, frontend tại `localhost:5173`; các cổng phải đang trống. Không dùng lại Vite server có thể đang trỏ tới database khác.
- `BrowserHost` là fixture opt-in trong test assembly, bị loại khỏi lượt API thông thường. Npm runner bật fixture này, chạy browser, báo kết quả rồi đóng host/xóa database. Tài khoản và fixture không nằm trong application assembly hoặc image publish. Mã chạy lại trong `tests/e2e` của frontend.
- Báo cáo Playwright và ảnh khi lỗi nằm tại `artifacts/procurement-acceptance/` của frontend, được gitignore. Không lưu trace/network dump có thể chứa token đăng nhập. Runner dùng session tạm và không ghi token/mật khẩu vào file trạng thái.
- Chạy thêm `npm run test:contracts`, `npm run build`, ESLint các source thay đổi và `git diff --check` ở cả hai repository.

## Ma trận bằng chứng

| Mã | Điều kiện cần kiểm tra | Bằng chứng tự động |
| --- | --- | --- |
| P6-01 | Giữ nguyên một/nhiều dòng trong task; chia tiếp; lỗi phân công rollback toàn bộ | `Incremental_split_assigns_whole_lines_atomically_and_filters_before_line_paging`, `Invalid_assignment_in_a_multi_task_split_rolls_back_every_task_line_version_and_event`; browser chia và phân công |
| P6-02 | Kho đủ vẫn chọn 0/một phần; chặn vượt tồn/nhu cầu/độ chính xác | `Selecting_stock_is_versioned_replayable_exclusive_and_blocks_other_workflows`, `Chosen_stock_drives_purchase_target_and_completed_receipts_reduce_remaining_without_double_counting`; frontend contracts; browser vật tư 0,5 |
| P6-03 | Cạnh tranh thiết bị và lượng vật tư hữu hạn | `Concurrent_tasks_cannot_reserve_the_same_device`, `Concurrent_staff_cannot_overcommit_fractional_material_stock_and_releasing_a_plan_makes_it_available_again` |
| P6-04 | Thiết bị giữ chỗ không dùng ở thao tác khác | `Selecting_stock_is_versioned_replayable_exclusive_and_blocks_other_workflows`, `Procurement_holds_block_repair_maintenance_and_direct_source_substitution_until_released` |
| P6-05 | Cấp phát đúng task/dòng/đơn vị, kể cả gọi API trực tiếp | `Shared_allocation_releases_holds_atomically_and_restores_both_sources_on_cancel`, `Selection_validates_roles_scope_department_and_versions_before_creating_any_document`, `Stock_reserved_for_QTTB_can_only_be_put_into_use_through_its_own_request` |
| P6-06 | Bỏ chọn/hủy nguồn/hủy và hoàn tất chứng từ bảo toàn giữ chỗ | `Allocation_transfers_reservations_and_cancellation_restores_them_until_source_cancellation`, `Cancelling_a_shared_material_issue_preserves_commitments_and_replacement_consumes_them_only_once` |
| P6-07 | Nhiều đợt/phiếu chung, chỉ tính nhập hoàn tất, gửi lặp không cộng lại | `Shared_material_receipts_track_fractional_batches_per_source_and_issue_all_selected_lines_together`, `Shared_equipment_receipt_binds_identical_source_codes_to_their_own_tasks_and_replays_one_command`, `Concurrent_receipts_cannot_duplicate_one_line_and_cancelling_a_pending_batch_restores_its_purchase_capacity`; browser thiết bị/vật tư |
| P6-08 | Gộp đúng loại/đơn vị; từ chối phạm vi sai | `Selection_validates_roles_scope_department_and_versions_before_creating_any_document`; browser lựa chọn không tương thích; frontend contracts |
| P6-09 | Thiết bị đã nhập và liên kết phiếu thuộc đúng task | `Shared_equipment_receipt_binds_identical_source_codes_to_their_own_tasks_and_replays_one_command`; browser phiếu nhập chung và tải lại trang |
| P6-10 | Cấp phát không giảm Đã nhập; Còn = 0 vẫn chờ giao nhận | `Selected_equipment_line_can_be_delivered_before_other_lines_and_later_receipts_complete_the_task`, `Material_selected_line_uses_its_own_commitment_and_does_not_require_other_lines_to_be_ready`; cả hai hành trình browser |
| P6-11 | Bộ lọc chạy trên server; phân trang theo dòng; reset lựa chọn và tải lại nhất quán | `Incremental_split_assigns_whole_lines_atomically_and_filters_before_line_paging`; browser 22 dòng, chuyển trang, kết hợp bộ lọc; frontend contracts |
| P6-12 | Dữ liệu cũ, quản lý/nhân viên/đơn vị, đổi phân công, sửa chữa và nghiệp vụ chung | `Legacy_split_commands_keep_their_original_hash_and_replay_after_contract_extension`, `Upgrade_backfills_line_ownership_without_inventing_stock_selections`, `A_shared_material_issue_cannot_be_edited_or_posted_by_an_employee_who_lost_one_source_assignment`; toàn bộ API và frontend contracts |

Browser thao tác thật trên giao diện để đăng nhập, chia/phân công, chọn đáp ứng, chọn dòng, lập chứng từ và kiểm tra dữ liệu sau tải lại. Các bước duyệt phiếu nhập, hoàn tất nhập, ghi sổ và xác nhận giao nhận dùng API thật trong helper để tập trung kiểm tra các màn mua sắm vừa thay đổi; không mock API hay response nghiệp vụ.

## Nghiệm thu trực tiếp

Sau khi kiểm thử tự động qua, người dùng xác nhận riêng:

- [ ] Bố cục, nhãn, bộ lọc và thao tác checkbox phù hợp cách làm việc thực tế.
- [ ] Thử phiếu chung từ nhiều task tại tổng quan và phiếu riêng từ chi tiết.
- [ ] Thử chứng từ nhập nhiều đợt, giao nhận và đối chiếu số Đã nhập/Còn trên dữ liệu nghiệm thu.
- [ ] Xác nhận quy tắc cấp đủ từng dòng đã chọn, giới hạn gộp cùng loại/đơn vị và phân quyền hiện hành.

Kết quả chạy thực tế, các lỗi đã sửa và giới hạn còn lại được ghi cuối file plan trong `Documents/docs/plan/procurement-task-allocation-and-fulfillment-plan.md`.
