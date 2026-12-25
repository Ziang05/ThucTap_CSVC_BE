using CSVC.UseCases.Devices;
using CSVC.Core.Accounts;
using CSVC.Core.Common;
using CSVC.Core.DamageReports;
using CSVC.Core.Devices;
using CSVC.Core.RepairRequests;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Abstractions.Security;
using CSVC.UseCases.Exceptions;
using CSVC.UseCases.Common;
using CSVC.UseCases.DamageReports;
using CSVC.UseCases.ServiceOrders;
using CSVC.UseCases.ServiceOrders.DTOs;
using CSVC.UseCases.Settings;
using CSVC.UseCases.Abstractions;
using System.Text.Json;

namespace CSVC.UseCases.RepairRequests;

public sealed class RepairRequestService(
    IRepository<RepairRequest> requests, IRepository<RepairRequestLine> lines, IRepairTaskRepository tasks, IRepairRequestSearchRepository search,
    IRepository<RepairRequestAttempt> attempts, IRepository<DamageSessionRepairAssignee> taskAssignees, IRepository<DeviceDamageSession> sessions, IDamageSessionRepository damageSessions,
    IServiceOrderRepository orders, IServiceOrderService serviceOrders,
    IRepository<ServiceOrderDeviceHold> holds, IRepository<ExportDeviceGuard> exportGuards,
    IUnitOfWork uow, IInventoryTransaction transaction, ICurrentAccount current,
    IEquipmentDepartmentPolicy equipment, TimeProvider clock, IRequestContext requestContext)
{
    public async Task<IReadOnlyList<RepairRequestSummary>> ListAsync(CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        Guid[] assigned = [];
        if (actor.Role == RoleCodes.EquipmentStaff)
        {
            var tasks = await sessions.FindAsync(x => x.RepairAssignees.Any(a => a.AccountId == actor.Id)
                && x.RepairRequestLineId.HasValue, ct);
            var assignedLineIds = tasks.Select(x => x.RepairRequestLineId!.Value).ToArray();
            assigned = (await lines.FindAsync(x => assignedLineIds.Contains(x.Id), ct)).Select(x => x.RequestId).Distinct().ToArray();
        }
        var visible = await requests.FindAsync(x => actor.Role == RoleCodes.EquipmentManager
            || x.DepartmentId == actor.DepartmentId && actor.Role == RoleCodes.DepartmentStaff
            || actor.Role == RoleCodes.EquipmentStaff && assigned.Contains(x.Id), ct);
        var departmentIds = visible.Select(x => x.DepartmentId).Distinct().ToArray();
        var departments = (await uow.Departments.FindAsync(x => departmentIds.Contains(x.Id), ct)).ToDictionary(x => x.Id);
        return visible.OrderByDescending(x => x.CreatedAt).ThenBy(x => x.Code)
            .Select(x => new RepairRequestSummary(x.Code, x.Title, departments[x.DepartmentId].Code, x.CreatedAt, x.ClosedAt.HasValue)).ToArray();
    }

    public async Task<PagedResult<RepairRequestListRow>> SearchAsync(RepairRequestSearchQuery query, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        if (query.CreatedFrom > query.CreatedTo) throw Invalid("The creation date range is invalid.");
        return await search.SearchAsync(query,
            actor.Role == RoleCodes.EquipmentStaff ? actor.Id : null,
            actor.Role == RoleCodes.DepartmentStaff ? actor.DepartmentId : null, ct);
    }

    public async Task<PagedResult<RepairTaskRow>> TasksAsync(RepairTaskQuery query, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        if (query.TaskFrom > query.TaskTo) throw Invalid("Khoảng ngày task không hợp lệ.");
        return await tasks.ListAsync(query, actor.Id,
            actor.Role == RoleCodes.EquipmentStaff ? actor.Id : null,
            actor.Role == RoleCodes.DepartmentStaff ? actor.DepartmentId : null, ct);
    }

    public async Task<IReadOnlyList<RepairOption>> DevicesAsync(string? search, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        if (actor.Role == RoleCodes.EquipmentStaff) throw Forbidden();
        var term = search?.Trim().ToUpperInvariant() ?? "";
        var devices = await uow.Devices.FindAsync(x => x.DepartmentId == actor.DepartmentId
            && x.Quantity == 1 && x.Status == EntityStatus.Active && x.Condition != DeviceCondition.Missing
            && (x.DeviceCode.Contains(term) || x.Name.ToUpper().Contains(term)), ct);
        var held = await uow.DeviceOperationHolds.FindDisposalHoldsAsync(devices.Select(x => x.Id).ToArray(), ct);
        return devices.Where(x => !held.Contains(x.Id)).OrderBy(x => x.DeviceCode).Take(100)
            .Select(x => new RepairOption(x.DeviceCode, x.Name)).ToArray();
    }

    public async Task<IReadOnlyList<RepairOption>> AssigneesAsync(CancellationToken ct)
    {
        var actor = await ActorAsync(ct, RoleCodes.EquipmentManager);
        var role = (await uow.Roles.FirstOrDefaultAsync(x => x.Code == RoleCodes.EquipmentStaff, ct))!;
        var profiles = (await uow.UserProfiles.FindAsync(x => x.DepartmentId == actor.DepartmentId, ct)).ToDictionary(x => x.Id);
        var profileIds = profiles.Keys.ToArray();
        var staff = await uow.Accounts.FindAsync(x => x.RoleId == role.Id && !x.IsLock && profileIds.Contains(x.UserProfileId), ct);
        return staff.OrderBy(x => x.AccountCode).Select(x => new RepairOption(x.AccountCode, profiles[x.UserProfileId].FullName)).ToArray();
    }

    public async Task<RepairRequestDetail> GetAsync(string code, CancellationToken ct)
    {
        var actor = await ActorAsync(ct);
        var request = await LoadAsync(code, false, ct);
        var allLines = await RequestLinesAsync(request.Id, ct);
        var lineIds = allLines.Select(x => x.Id).ToArray();
        var assignedTasks = (await sessions.FindAsync(x => x.RepairRequestLineId.HasValue
                && lineIds.Contains(x.RepairRequestLineId.Value), ct))
            .ToDictionary(x => x.RepairRequestLineId!.Value);
        var taskIds = assignedTasks.Values.Select(x => x.Id).ToArray();
        var team = (await taskAssignees.FindAsync(x => taskIds.Contains(x.DamageSessionId), ct))
            .ToLookup(x => x.DamageSessionId, x => x.AccountId);
        var visible = actor.Role == RoleCodes.EquipmentStaff ? allLines.Where(x =>
            assignedTasks.TryGetValue(x.Id, out var task) && team[task.Id].Contains(actor.Id)).ToArray() : allLines;
        if (visible.Length == 0 || actor.Role == RoleCodes.DepartmentStaff && request.DepartmentId != actor.DepartmentId)
            throw Missing();
        var history = await HistoryAsync(visible, ct);
        var department = (await uow.Departments.GetByIdAsync(request.DepartmentId, ct))!;
        var manager = actor.Role == RoleCodes.EquipmentManager;
        var open = !request.ClosedAt.HasValue;
        var deviceIds = visible.Select(x => x.DeviceId).ToArray();
        var devices = await tasks.GetDevicesAsync(deviceIds, ct);
        var openSessions = manager && open
            ? (await sessions.FindAsync(x => deviceIds.Contains(x.DeviceId) && x.ClosedAt == null, ct)).ToDictionary(x => x.DeviceId)
            : [];
        var assigneeIds = team.SelectMany(x => x).Distinct().ToArray();
        var assignees = (await uow.Accounts.FindAsync(x => assigneeIds.Contains(x.Id), ct)).ToDictionary(x => x.Id);
        var profileIds = assignees.Values.Select(x => x.UserProfileId).ToArray();
        var profiles = (await uow.UserProfiles.FindAsync(x => profileIds.Contains(x.Id), ct)).ToDictionary(x => x.Id);
        var items = new List<RepairLineDetail>(visible.Length);
        foreach (var line in visible)
        {
            var device = devices[line.DeviceId];
            var session = assignedTasks.GetValueOrDefault(line.Id);
            var documents = history[line.Id];
            RepairTaskDetail? task = null;
            if (session is not null)
            {
                var members = team[session.Id].Select(id => assignees[id])
                    .OrderBy(x => x.AccountCode).Select(x => new RepairOption(x.AccountCode, profiles[x.UserProfileId].FullName)).ToArray();
                var canAttempt = open && session.ClosedAt is null && !line.Stopped && actor.Role == RoleCodes.EquipmentStaff
                    && team[session.Id].Contains(actor.Id) && CanStart(documents);
                task = new(session.Id, members[0].Code, members[0].Name, session.RepairAssignedAt!.Value,
                    session.ClosedAt.HasValue, canAttempt && device.CreationBlock is null)
                {
                    Assignees = members,
                    CreationBlock = canAttempt ? device.CreationBlock : null
                };
            }

            var canAssign = manager && open && !line.Stopped;
            string? assignmentBlock = null;
            if (canAssign)
            {
                var currentSession = openSessions.GetValueOrDefault(line.DeviceId);
                if (session?.ClosedAt is not null)
                    assignmentBlock = "SessionClosed";
                else if (currentSession is not null && await IsAssignedElsewhereAsync(currentSession, line.Id, ct))
                    assignmentBlock = "AlreadyAssigned";
            }

            items.Add(new(line.Id, device.DeviceCode, device.Name, line.Description, line.Stopped,
                HasResult(documents), canAssign && assignmentBlock is null, assignmentBlock, task,
                documents.Select(ToDetail).ToArray()));
        }
        return new(request.Code, request.Title, department.Code, request.CreatedAt, request.ClosedAt, request.CloseReason,
            request.Version, manager && open, manager && open && await CanCloseAsync(history, ct),
            items.OrderBy(x => x.DeviceCode).ToArray());
    }

    public Task<string> CreateAsync(NewRepairRequest input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ActorAsync(token);
            if (actor.Role is not (RoleCodes.DepartmentStaff or RoleCodes.EquipmentManager)) throw Forbidden();
            var title = input.Title.Trim();
            if (input.RequestId == Guid.Empty || title.Length == 0 || input.Lines.Any(x => x is null || string.IsNullOrWhiteSpace(x.Description)))
                throw Invalid("Provide a title and a description for each device.");
            var codes = input.Lines.Select(x => BusinessCode.Normalize(x.DeviceCode) ?? "").ToArray();
            if (codes.Distinct().Count() != codes.Length) throw Invalid("Each device can appear only once.");
            var devices = (await uow.Devices.FindAsync(x => codes.Contains(x.DeviceCode) && x.DepartmentId == actor.DepartmentId,
                token)).ToDictionary(x => x.DeviceCode);
            foreach (var device in devices.Values)
                DeviceLifecycle.RequireNotDisposed(device.DisposedAt);
            if (devices.Count != codes.Length || devices.Values.Any(x => x.Quantity != 1 || x.Status != EntityStatus.Active))
                throw Invalid("Select received, active devices in your department.");
            var previous = await requests.GetByIdAsync(input.RequestId, token);
            if (previous is not null)
            {
                var previousLines = await RequestLinesAsync(previous.Id, token);
                if (previous.CreatedById != actor.Id || previous.Title != title
                    || previousLines.Length != codes.Length
                    || codes.Where((code, i) => !previousLines.Any(l => l.DeviceId == devices[code].Id
                        && l.Description == input.Lines[i].Description.Trim())).Any())
                    throw Conflict("The request identifier was already used.");
                return previous.Code;
            }
            var missingCodes = codes.Where(code => devices[code].Condition == DeviceCondition.Missing).ToArray();
            if (missingCodes.Length > 0)
                throw new UseCaseException(FailureKind.Conflict, "REPAIR_DEVICE_MISSING",
                    $"Hãy bỏ thiết bị thất lạc ({string.Join(", ", missingCodes)}) khỏi yêu cầu sửa chữa rồi gửi lại.");
            await uow.DeviceOperationHolds.RequireUnheldForDisposalAsync(devices.Values.Select(x => x.Id).ToArray(), token);
            var request = new RepairRequest
            {
                Id = input.RequestId, Code = $"YCSC-{input.RequestId:N}".ToUpperInvariant(), Title = title,
                DepartmentId = actor.DepartmentId, CreatedById = actor.Id, CreatedAt = clock.GetUtcNow()
            };
            await requests.AddAsync(request, token);
            await lines.AddRangeAsync(codes.Select((code, i) => new RepairRequestLine
            {
                RequestId = request.Id, DeviceId = devices[code].Id, Description = input.Lines[i].Description.Trim()
            }), token);
            foreach (var device in devices.Values)
                await AuditAsync(request, device.Id, actor.Id, "REPAIR_REQUEST_CREATED", null,
                    new { request.Title, device.DeviceCode, description = input.Lines[Array.IndexOf(codes, device.DeviceCode)].Description }, token);
            return request.Code;
        }, ct);

    public Task AssignAsync(string code, AssignRepairRequest input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var manager = await ActorAsync(token, RoleCodes.EquipmentManager);
            var request = await LoadAsync(code, true, token);
            RequireOpen(request, input.Version);
            var codes = input.AssigneeCodes ?? (input.AssigneeCode is { } legacyCode ? [legacyCode] : []);
            if (codes.Count is < 1 or > 50 || codes.Any(x => string.IsNullOrWhiteSpace(x) || x.Length > 32))
                throw Invalid("Chọn từ 1 đến 50 nhân viên phụ trách.");
            var assigneeIds = new HashSet<Guid>();
            foreach (var assigneeCode in codes)
            {
                var assignee = await uow.Accounts.GetActiveByCodeAsync(assigneeCode, token);
                if (assignee is null || (await uow.Roles.GetByIdAsync(assignee.RoleId, token))?.Code != RoleCodes.EquipmentStaff)
                    throw Invalid("Chọn tài khoản nhân viên quản trị thiết bị đang hoạt động.");
                var profile = (await uow.UserProfiles.GetByIdAsync(assignee.UserProfileId, token))!;
                await equipment.RequireMemberAsync(RoleCodes.EquipmentStaff, profile.DepartmentId, token);
                if (!assigneeIds.Add(assignee.Id)) throw Invalid("Mỗi nhân viên chỉ được chọn một lần.");
            }
            var selected = await lines.FindAsync(x => x.RequestId == request.Id && input.LineIds.Contains(x.Id), token);
            if (selected.Count != input.LineIds.Count) throw Invalid("Select distinct lines on this request.");
            if (selected.Any(x => x.Stopped)) throw Conflict("Task đã dừng xử lý.");
            var deviceIds = selected.Select(x => x.DeviceId).ToArray();
            await transaction.LockDevicesAsync(deviceIds, token);
            await uow.DeviceOperationHolds.RequireUnheldForDisposalAsync(deviceIds, token);
            await RequireCommonDraftAssigneeAsync(input.LineIds, assigneeIds, token);
            var now = clock.GetUtcNow();
            foreach (var line in selected)
            {
                var device = await uow.Devices.GetByIdAsync(line.DeviceId, token) ?? throw Missing();
                DeviceLifecycle.RequireNotDisposed(device.DisposedAt);
                var openSession = await damageSessions.FindOpenAsync(line.DeviceId, token);
                var openSessionId = openSession?.Id;
                if (await sessions.ExistsAsync(x => x.RepairRequestLineId == line.Id && x.Id != openSessionId, token))
                    throw Conflict("This line already belongs to another damage session.");
                var existingAssignment = openSession?.RepairRequestLineId == line.Id;
                if (!existingAssignment)
                {
                    if (device.Quantity != 1 || device.Status != EntityStatus.Active || device.Condition == DeviceCondition.Missing)
                        throw Conflict("Chỉ phân công thiết bị đã tiếp nhận, đang hoạt động và không thất lạc.");
                    if (openSession is not null && await IsAssignedElsewhereAsync(openSession, line.Id, token))
                        throw Conflict("The damage session is already assigned on another open request.");
                    if (openSession is not null && await damageSessions.HasActiveRepairAsync(openSession.Id, token))
                        throw Conflict("Finish the active repair for this damage session before assigning it.");
                    if (openSession?.RepairRequestLineId is not null)
                    {
                        // Keep the closed request's task, team and orders together. Only one session may be open per device.
                        openSession.ClosedAt = now;
                        openSession.ClosedByAccountId = manager.Id;
                        openSession.Version++;
                        await uow.CommitAsync(token);
                        openSession = null;
                    }
                }
                var session = openSession ?? new DeviceDamageSession
                {
                    DeviceId = line.DeviceId, OpenedAt = now, OpenedByAccountId = manager.Id
                };
                if (!existingAssignment) session.RepairAssignedByAccountId = manager.Id;
                if (openSession is not null) session.Version++;

                session.RepairRequestLineId = line.Id;
                session.RepairAssigneeAccountId = assigneeIds.First();
                session.RepairAssignedAt = now;
                if (openSession is null) await sessions.AddAsync(session, token);

                var previous = await taskAssignees.FindAsync(x => x.DamageSessionId == session.Id, token);
                await AuditAsync(request, line.DeviceId, manager.Id, "REPAIR_TASK_ASSIGNED",
                    new { assignees = previous.Select(x => x.AccountId).OrderBy(x => x).ToArray() },
                    new { taskId = session.Id, assignees = assigneeIds.OrderBy(x => x).ToArray(), lineId = line.Id }, token);
                await taskAssignees.DeleteRangeAsync(previous.Where(x => !assigneeIds.Contains(x.AccountId)), token);
                var previousIds = previous.Select(x => x.AccountId).ToHashSet();
                await taskAssignees.AddRangeAsync(assigneeIds.Where(id => !previousIds.Contains(id)).Select(id =>
                    new DamageSessionRepairAssignee { DamageSessionId = session.Id, AccountId = id }), token);
            }
            request.Version++;
            return true;
        }, ct);

    private async Task RequireCommonDraftAssigneeAsync(IReadOnlyList<Guid> lineIds, HashSet<Guid> assigneeIds, CancellationToken ct)
    {
        // All selected lines receive the same team. Only unchanged lines can limit who can manage the whole draft.
        var unchanged = await attempts.FindAsync(a => a.Order.Status == ServiceWorkflowStatus.Created
            && !lineIds.Contains(a.LineId)
            && a.Order.RepairRequestAttempts.Any(other => lineIds.Contains(other.LineId)), ct);
        if (unchanged.Count == 0) return;

        var sessionIds = unchanged.Select(a => a.DamageSessionId).ToArray();
        var members = (await taskAssignees.FindAsync(m => sessionIds.Contains(m.DamageSessionId)
            && assigneeIds.Contains(m.AccountId), ct)).ToLookup(m => m.DamageSessionId, m => m.AccountId);
        foreach (var draft in unchanged.GroupBy(a => a.OrderId))
        {
            if (!assigneeIds.Any(id => draft.All(a => members[a.DamageSessionId].Contains(id))))
                throw new UseCaseException(FailureKind.Conflict, "REPAIR_DRAFT_COMMON_ASSIGNEE_REQUIRED",
                    "Cần ít nhất một nhân viên phụ trách tất cả thiết bị trên cùng phiếu sửa chữa nháp.");
        }
    }

    public Task<string> StartAsync(string code, Guid taskId, StartRepairAttempt input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ActorAsync(token, RoleCodes.EquipmentStaff);
            var request = await LoadAsync(code, true, token);
            var session = await sessions.GetByIdAsync(taskId, token);
            if (session?.RepairRequestLineId is not { } lineId) throw Missing();
            var line = await lines.FirstOrDefaultAsync(x => x.Id == lineId && x.RequestId == request.Id, token) ?? throw Missing();
            if (session.RepairAssignedByAccountId is not { } managerId
                || !await taskAssignees.ExistsAsync(x => x.DamageSessionId == taskId && x.AccountId == actor.Id, token))
                throw Forbidden();
            if (input.RequestId == Guid.Empty || !Enum.IsDefined(input.Method)) throw Invalid("Select a repair method.");
            var prior = await attempts.GetByIdAsync(input.RequestId, token);
            if (prior is not null)
            {
                var order = await GetOrderAsync(prior.OrderId, token);
                if (prior.LineId != line.Id || prior.DamageSessionId != session.Id || order.Items.Single(x => x.DamageSessionId == taskId).ExecutionMethod != input.Method)
                    throw Conflict("The attempt identifier was already used.");
                return order.DisplayCode;
            }
            RequireOpen(request);
            if (session.ClosedAt.HasValue) throw Conflict("The assigned damage session is closed.");
            var history = await HistoryAsync([line], token);
            if (!CanStart(history[line.Id])) throw Conflict("Finish the current attempt before starting another repair.");
            if (await orders.GetByCreateRequestAsync(input.RequestId, token) is not null)
                throw Conflict("The attempt identifier was already used for another document.");
            var device = (await uow.Devices.GetByIdAsync(line.DeviceId, token))!;
            var orderDto = await serviceOrders.StartAssignedRepairAsync(new CreateServiceOrderRequest
            {
                RequestId = input.RequestId, OrderType = ServiceOrderType.Repair,
                Items = [new ServiceItemRequest
                {
                    DeviceCode = device.DeviceCode, DamageSessionId = session.Id,
                    WorkDescription = line.Description, ExecutionMethod = input.Method
                }]
            }, managerId, token);
            await uow.CommitAsync(token);
            var created = await orders.GetByCreateRequestAsync(input.RequestId, token)
                ?? throw new InvalidOperationException("The repair order was not persisted.");
            await attempts.AddAsync(new RepairRequestAttempt
            {
                Id = input.RequestId, LineId = line.Id, DamageSessionId = session.Id, OrderId = created.Id,
                Number = history[line.Id].Count + 1
            }, token);
            request.Version++;
            await AuditAsync(request, line.DeviceId, actor.Id, "REPAIR_TASK_STARTED", null,
                new { taskId, orderCode = orderDto.DisplayCode, input.Method }, token);
            return orderDto.DisplayCode;
        }, ct);

    public Task<string> StartSelectedTasksAsync(CreateServiceOrderRequest input, CancellationToken ct, bool saveDraft = false)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ActorAsync(token, RoleCodes.EquipmentStaff);
            if (input.OrderType != ServiceOrderType.Repair || input.RequestId == Guid.Empty || input.Items.Count is < 1 or > 100
                || input.Items.Any(item => item?.DamageSessionId is not Guid id || id == Guid.Empty))
                throw Invalid("Chọn các task sửa chữa đã được giao.");
            var sessionIds = input.Items.Select(item => item.DamageSessionId!.Value).ToArray();
            if (sessionIds.Distinct().Count() != sessionIds.Length)
                throw Invalid("Mỗi task chỉ được chọn một lần.");

            var selected = (await sessions.FindAsync(x => sessionIds.Contains(x.Id), token)).ToArray();
            if (selected.Length != sessionIds.Length) throw Missing();
            if (selected.Any(x => x.RepairRequestLineId is null || x.RepairAssignedByAccountId is null)
                || (await taskAssignees.FindAsync(x => sessionIds.Contains(x.DamageSessionId) && x.AccountId == actor.Id, token)).Count != sessionIds.Length)
                throw Forbidden();

            var approvers = selected.Select(x => x.RepairAssignedByAccountId!.Value).Distinct().ToArray();
            if (approvers.Length != 1)
                throw Conflict("Chọn các task do cùng một trưởng phòng phân công.");

            var existing = await orders.GetByCreateRequestAsync(input.RequestId, token);
            if (existing is not null)
            {
                var registered = await attempts.FindAsync(x => x.OrderId == existing.Id, token);
                if (!registered.Select(x => x.DamageSessionId).ToHashSet().SetEquals(sessionIds))
                    throw Conflict("Mã lưu phiếu đã được dùng cho các task khác.");
                return (await (saveDraft
                    ? serviceOrders.CreateAssignedRepairDraftAsync(input, approvers[0], token)
                    : serviceOrders.StartAssignedRepairAsync(input, approvers[0], token))).DisplayCode;
            }

            var lineIds = selected.Select(x => x.RepairRequestLineId!.Value).ToArray();
            var selectedLines = (await lines.FindAsync(x => lineIds.Contains(x.Id), token)).ToArray();
            var requestIds = selectedLines.Select(x => x.RequestId).Distinct().ToArray();
            var relatedRequests = new List<RepairRequest>();
            foreach (var requestId in requestIds)
            {
                var request = await requests.GetByIdAsync(requestId, token) ?? throw Missing();
                RequireOpen(request);
                relatedRequests.Add(request);
            }
            var history = await HistoryAsync(selectedLines, token);
            if (selected.Any(x => x.ClosedAt.HasValue) || selectedLines.Any(x => x.Stopped || !CanStart(history[x.Id])))
                throw Conflict("Một task đã đóng, dừng hoặc có phiếu đang xử lý. Tải lại danh sách và chọn lại.");

            var order = await (saveDraft
                ? serviceOrders.CreateAssignedRepairDraftAsync(input, approvers[0], token)
                : serviceOrders.StartAssignedRepairAsync(input, approvers[0], token));
            await uow.CommitAsync(token);
            var created = await orders.GetByCreateRequestAsync(input.RequestId, token)
                ?? throw new InvalidOperationException("The repair order was not persisted.");
            foreach (var session in selected)
            {
                var lineId = session.RepairRequestLineId!.Value;
                await attempts.AddAsync(new RepairRequestAttempt
                {
                    Id = Guid.NewGuid(), LineId = lineId, DamageSessionId = session.Id,
                    OrderId = created.Id, Number = history[lineId].Count + 1,
                }, token);
                var related = relatedRequests.Single(r => r.Id == selectedLines.Single(l => l.Id == lineId).RequestId);
                await AuditAsync(related, session.DeviceId, actor.Id, "REPAIR_TASK_STARTED", null,
                    new { taskId = session.Id, orderCode = order.DisplayCode, saveDraft }, token);
            }
            foreach (var request in relatedRequests) request.Version++;
            return order.DisplayCode;
        }, ct);

    public Task CloseAsync(string code, CloseRepairRequest input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var manager = await ActorAsync(token, RoleCodes.EquipmentManager);
            var request = await LoadAsync(code, true, token);
            RequireOpen(request, input.Version);
            var requestLines = await RequestLinesAsync(request.Id, token);
            var history = await HistoryAsync(requestLines, token);
            if (!await CanCloseAsync(history, token))
                throw Conflict("Finish open orders, receive exported devices, and clear device holds before closing.");
            var unfinished = requestLines.Where(x => !HasResult(history[x.Id])).ToArray();
            if (unfinished.Length != input.StopLineIds.Count || !unfinished.Select(x => x.Id).ToHashSet().SetEquals(input.StopLineIds))
                throw Conflict("Confirm every unfinished line before closing.");
            if (unfinished.Length > 0 && string.IsNullOrWhiteSpace(input.Reason))
                throw Invalid("Enter a reason for stopping unfinished lines.");
            foreach (var line in unfinished)
            {
                line.Stopped = true;
                lines.Update(line);
            }
            request.ClosedAt = clock.GetUtcNow();
            request.ClosedById = manager.Id;
            request.CloseReason = string.IsNullOrWhiteSpace(input.Reason) ? null : input.Reason.Trim();
            request.Version++;
            foreach (var line in requestLines)
                await AuditAsync(request, line.DeviceId, manager.Id, "REPAIR_REQUEST_CLOSED", null,
                    new { request.ClosedAt, request.CloseReason, line.Stopped }, token);
            return true;
        }, ct);

    private Task AuditAsync(RepairRequest request, Guid deviceId, Guid actorId, string action, object? before, object after, CancellationToken ct)
        => uow.DeviceHistories.AddAsync(new DeviceHistory
        {
            DeviceId = deviceId, RequestId = requestContext.RequestId, ActorAccountId = actorId,
            // A batch shares its request ID; device history keys each action within that request.
            ActionCode = $"{action}_{deviceId:N}", Outcome = AuditOutcome.Success, OccurredAt = clock.GetUtcNow(),
            BeforeData = before is null ? null : JsonSerializer.Serialize(before),
            AfterData = JsonSerializer.Serialize(new { requestCode = request.Code, request.Title, details = after })
        }, ct);

    private async Task<bool> IsAssignedElsewhereAsync(DeviceDamageSession session, Guid lineId, CancellationToken ct)
    {
        if (session.RepairRequestLineId is not { } otherLineId || otherLineId == lineId) return false;
        var otherLine = (await lines.GetByIdAsync(otherLineId, ct))!;
        return !await requests.ExistsAsync(x => x.Id == otherLine.RequestId && x.ClosedAt != null, ct);
    }

    private async Task<bool> CanCloseAsync(Dictionary<Guid, List<RepairDocument>> history, CancellationToken ct)
    {
        var documents = history.Values.SelectMany(x => x).ToArray();
        if (documents.Any(x => x.Status is not (ServiceWorkflowStatus.Completed or ServiceWorkflowStatus.Canceled)
            || x.Shipments.Any(s => s.Item.Result == ExportResult.Success && s.Item.ReturnItem is null)))
            return false;
        var items = documents.Select(x => x.Item.Id).ToArray();
        var exportItems = documents.SelectMany(x => x.Shipments).Select(x => x.Item.Id).ToArray();
        return !await holds.ExistsAsync(x => items.Contains(x.ServiceOrderItemId), ct)
            && !await exportGuards.ExistsAsync(x => exportItems.Contains(x.ExportSlipItemId), ct);
    }

    private async Task<Dictionary<Guid, List<RepairDocument>>> HistoryAsync(RepairRequestLine[] requestLines, CancellationToken ct)
    {
        var history = requestLines.ToDictionary(x => x.Id, _ => new List<RepairDocument>());
        var ids = history.Keys.ToArray();
        var records = await attempts.FindAsync(x => ids.Contains(x.LineId), ct);
        if (records.Count == 0) return history;
        var orderIds = records.Select(x => x.OrderId).Distinct().ToArray();
        var documents = (await orders.GetAggregatesByIdsAsync(orderIds, ct)).ToDictionary(x => x.Id);
        foreach (var record in records.OrderByDescending(x => x.Number))
        {
            var order = documents[record.OrderId];
            history[record.LineId].Add(new(order, order.Items.Single(x => x.DamageSessionId == record.DamageSessionId)));
        }
        return history;
    }

    private async Task<ServiceOrder> GetOrderAsync(Guid id, CancellationToken ct)
        => (await orders.GetAggregatesByIdsAsync([id], ct)).Single();

    private sealed record RepairDocument(ServiceOrder Order, ServiceOrderItem Item)
    {
        public ServiceWorkflowStatus Status => Order.Status == ServiceWorkflowStatus.InProgress && HasFinalResult
            ? ServiceWorkflowStatus.Completed : Order.Status;
        public bool HasFinalResult => Item.ExecutionStatus is ServiceItemStatus.Completed or ServiceItemStatus.Failed or ServiceItemStatus.NotExecuted;
        public IEnumerable<(string Code, ExportSlipItem Item, ServiceWorkflowStatus Status)> Shipments => Order.ExportSlips.OrderBy(x => x.SequenceNo)
            .SelectMany(slip => slip.Items.Where(item => item.ServiceOrderItemId == Item.Id).Select(item => (slip.DisplayCode, item, slip.Status)));
    }

    private static RepairAttemptDetail ToDetail(RepairDocument document)
        => new(document.Order.DisplayCode, document.Item.ExecutionMethod, document.Status, document.Item.ExecutionStatus,
            document.Item.ResultDescription, document.Shipments.Select(x =>
                new RepairShipmentDetail(x.Code, x.Item.Result, x.Item.ReturnItem?.ReturnSlip.DisplayCode) { Status = x.Status }).ToArray());

    private static RepairDocument? Latest(IReadOnlyList<RepairDocument> documents)
        => documents.FirstOrDefault(x => x.Status != ServiceWorkflowStatus.Canceled);

    private static bool HasResult(IReadOnlyList<RepairDocument> documents)
        => Latest(documents) is { Status: ServiceWorkflowStatus.Completed, HasFinalResult: true };

    private static bool CanStart(IReadOnlyList<RepairDocument> documents)
        => Latest(documents) is not { } document || document.Status == ServiceWorkflowStatus.Completed
            && document.Item.ExecutionStatus is ServiceItemStatus.Failed or ServiceItemStatus.NotExecuted;

    private async Task<RepairRequest> LoadAsync(string code, bool tracked, CancellationToken ct)
    {
        var normalized = BusinessCode.Normalize(code);
        var request = tracked
            ? await requests.FirstOrDefaultTrackedAsync(x => x.Code == normalized, ct)
            : await requests.FirstOrDefaultAsync(x => x.Code == normalized, ct);
        return request ?? throw Missing();
    }

    private async Task<RepairRequestLine[]> RequestLinesAsync(Guid id, CancellationToken ct)
        => (await lines.FindAsync(x => x.RequestId == id, ct)).ToArray();

    private async Task<Actor> ActorAsync(CancellationToken ct, string? requiredRole = null)
    {
        if (current.AccountId is not { } id || current.SessionId is not { } sessionId
            || !await uow.AuthSessions.ExistsAsync(x => x.Id == sessionId && x.AccountId == id && x.IsActive
                && x.ExpiresAt > clock.GetUtcNow(), ct))
            throw new UseCaseException(FailureKind.Unauthorized, "REPAIR_REQUEST_UNAUTHORIZED", "Sign in again.");
        var account = await uow.Accounts.GetByIdAsync(id, ct);
        if (account is null || account.IsLock) throw Forbidden();
        var role = (await uow.Roles.GetByIdAsync(account.RoleId, ct))?.Code;
        var profile = await uow.UserProfiles.GetByIdAsync(account.UserProfileId, ct);
        if (profile is null || role is not (RoleCodes.EquipmentManager or RoleCodes.EquipmentStaff or RoleCodes.DepartmentStaff)
            || requiredRole is not null && role != requiredRole) throw Forbidden();
        if (role != RoleCodes.DepartmentStaff) await equipment.RequireMemberAsync(role, profile.DepartmentId, ct);
        return new(id, role, profile.DepartmentId);
    }

    private static void RequireOpen(RepairRequest request, int? version = null)
    {
        if (request.ClosedAt.HasValue) throw Conflict("This repair request is closed.");
        if (version.HasValue && request.Version != version) throw Conflict("The repair request changed. Reload and try again.");
    }

    private static UseCaseException Missing() => new(FailureKind.NotFound, "REPAIR_REQUEST_NOT_FOUND", "Repair request not found.");
    private static UseCaseException Forbidden() => new(FailureKind.Forbidden, "REPAIR_REQUEST_FORBIDDEN", "This account cannot perform the repair request action.");
    private static UseCaseException Conflict(string message) => new(FailureKind.Conflict, "REPAIR_REQUEST_CONFLICT", message);
    private static UseCaseException Invalid(string message) => new(FailureKind.Validation, "REPAIR_REQUEST_INVALID", message);
    private sealed record Actor(Guid Id, string Role, Guid DepartmentId);
}
