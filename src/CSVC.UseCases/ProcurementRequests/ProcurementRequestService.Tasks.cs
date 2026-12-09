using CSVC.Core.Accounts;
using CSVC.Core.Common;
using CSVC.Core.ProcurementRequests;

namespace CSVC.UseCases.ProcurementRequests;

public sealed partial class ProcurementRequestService
{
    public async Task<IReadOnlyList<RequestAssigneeDto>> TaskAssigneesAsync(CancellationToken ct)
    {
        var actor = await ReadActorAsync(ct);
        return await requests.TaskAssigneesAsync(ct, actor.Role == RoleCodes.DepartmentStaff ? actor.DepartmentCode : null,
            actor.Role == RoleCodes.EquipmentStaff ? actor.Id : null);
    }

    public Task SplitAsync(string code, SplitSourceRequest input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ReadActorAsync(token); Validate(input);
            if (actor.Role != RoleCodes.EquipmentManager) throw ForbiddenSource();
            var request = await requests.GetAsync(code, true, token) ?? throw Missing();
            var hash = CommandHash(request.DisplayCode, input);
            if (await ReplayCommandAsync(request, input.RequestId, actor.Id, hash, token)) return true;
            await EditableAsync(code, input.Version, token);
            if (request.ParentRequestId is not null || request.Tasks.Count != 0)
                throw Conflict("SOURCE_ALREADY_SPLIT", "Only an unsplit source request can be split into tasks.");
            if (request.Status != ProcurementRequestStatus.Received)
                throw Conflict("SOURCE_ALREADY_STARTED", "Split tasks before starting the request workflow.");
            if (request.RequiresReview || request.MappingIssue is not null)
                throw Conflict("SOURCE_REQUEST_NOT_READY", "Resolve source references before splitting tasks.");
            if ((await workflow.DocumentsAsync(request, token)).Any(d => d.Open || d.Executed))
                throw Conflict("SOURCE_DOCUMENTS_EXIST", "Requests with existing work must finish their current workflow.");
            foreach (var plan in input.Tasks)
            {
                if (plan is null) throw Invalid("Task plans cannot be null.");
                Validate(plan);
                if (string.IsNullOrWhiteSpace(plan.Title)) throw Invalid("Every task needs a title.");
            }
            var codes = input.Tasks.SelectMany(t => t.SourceLineCodes).Select(BusinessCode.Normalize).ToArray();
            if (codes.Length != request.Lines.Count || codes.Distinct().Count() != codes.Length
                || request.Lines.Any(l => !codes.Contains(l.SourceLineCode)))
                throw Invalid("Every source line must belong to exactly one task; empty, duplicate or unknown lines are invalid.");
            foreach (var plan in input.Tasks)
            {
                var selected = plan.SourceLineCodes.Select(BusinessCode.Normalize).ToHashSet();
                var task = CreateTask(request, plan.Title.Trim(), Guid.NewGuid().ToString("N"),
                    request.Lines.Where(l => selected.Contains(l.SourceLineCode)));
                request.Tasks.Add(task);
                await AuditAsync(task, actor.Id, "TASK_CREATED", "Received", request.DisplayCode, token);
            }
            request.AssigneeAccountId = null; request.AssignedByAccountId = null; request.AssignedAt = null;
            request.Version++;
            await CommandEventAsync(request, input.RequestId, actor.Id, hash, "REQUEST_SPLIT", "Split",
                request.Tasks.Select(t => new { t.DisplayCode, t.Title, sourceLineCodes = t.Lines.Select(l => l.SourceLineCode) }).ToArray(), token);
            return true;
        }, ct);

    public Task AssignRepairLinesAsync(string code, AssignRepairLinesRequest input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ReadActorAsync(token);
            if (actor.Role != RoleCodes.EquipmentManager) throw ForbiddenSource();
            Validate(input);
            var request = await requests.GetAsync(code, true, token) ?? throw Missing();
            var hash = CommandHash(request.DisplayCode, input);
            if (await ReplayCommandAsync(request, input.RequestId, actor.Id, hash, token)) return true;
            await EditableAsync(code, input.Version, token);
            if (!CanAssignRepairLines(request) || (request.Tasks.Count == 0 && (await workflow.DocumentsAsync(request, token)).Any(d => d.Open || d.Executed)))
                throw Conflict("REPAIR_LINES_NOT_ASSIGNABLE", "This repair request is not ready for line assignment.");

            var codes = input.SourceLineCodes.Select(BusinessCode.Normalize).ToArray();
            var selected = request.Lines.Where(l => l.Kind == ProcurementLineKind.Equipment
                && l.DeviceCode is not null && codes.Contains(l.SourceLineCode)).ToArray();
            if (selected.Length != codes.Length)
                throw Invalid("Select distinct equipment lines with mapped devices.");
            if (selected.Any(l => request.Tasks.Any(t => t.TaskGroupKey == ProcurementRequest.RepairLineTaskPrefix + l.SourceLineCode)))
                throw Conflict("REPAIR_LINE_ALREADY_ASSIGNED", "One or more lines already have tasks. Open the task to change its assignee.");

            var assignee = await RequireAssigneeAsync(input.AssigneeAccountCode, token);
            var assignedAt = clock.GetUtcNow();
            var created = new List<ProcurementRequest>();
            foreach (var line in selected)
            {
                var task = CreateTask(request, line.Description[..Math.Min(line.Description.Length, 200)],
                    ProcurementRequest.RepairLineTaskPrefix + line.SourceLineCode, [line]);
                task.AssigneeAccountId = assignee;
                task.AssignedByAccountId = actor.Id;
                task.AssignedAt = assignedAt;
                request.Tasks.Add(task);
                created.Add(task);
                await AuditAsync(task, actor.Id, "TASK_CREATED", "Received", request.DisplayCode, token);
                await AuditAsync(task, actor.Id, "ASSIGNMENT_CHANGED", "Assigned", input.AssigneeAccountCode, token);
            }

            request.Version++;
            await CommandEventAsync(request, input.RequestId, actor.Id, hash, "REPAIR_LINES_ASSIGNED", "Assigned",
                new { assigneeAccountCode = BusinessCode.Normalize(input.AssigneeAccountCode),
                    tasks = created.Select(t => new { t.DisplayCode, t.Lines.Single().SourceLineCode }).ToArray() }, token);
            return true;
        }, ct);

    private static bool CanAssignRepairLines(ProcurementRequest request)
        => request.ParentRequestId is null && request.RequestType == ProcurementRequestType.Repair && request.WorkflowVersion >= 2
            && request.Status == ProcurementRequestStatus.Received && request.AssigneeAccountId is null
            && !request.RequiresReview && request.MappingIssue is null
            && request.Tasks.All(t => t.TaskGroupKey?.StartsWith(ProcurementRequest.RepairLineTaskPrefix, StringComparison.Ordinal) == true);

    private ProcurementRequest CreateTask(ProcurementRequest request, string title, string key, IEnumerable<ProcurementRequestLine> selected)
        => new()
        {
            DisplayCode = CSVC.UseCases.Common.FeatureCode.New("TASK"), ParentRequestId = request.Id,
            TaskGroupKey = key, Source = request.Source, ExternalCode = request.ExternalCode,
            RequestType = request.RequestType, Title = title, RequestingDepartmentCode = request.RequestingDepartmentCode,
            Contact = request.Contact, ContractReference = request.ContractReference, SupplierReference = request.SupplierReference,
            Notes = request.Notes, SourceStatus = request.SourceStatus, SourceCreatedAt = request.SourceCreatedAt,
            SourceUpdatedAt = request.SourceUpdatedAt, ReceivedAt = clock.GetUtcNow(), SourceVersion = request.SourceVersion,
            WorkflowVersion = request.WorkflowVersion, Status = ProcurementRequestStatus.Received,
            AssigneeAccountId = request.AssigneeAccountId, AssignedByAccountId = request.AssignedByAccountId, AssignedAt = request.AssignedAt,
            Lines = selected.Select(l => new ProcurementRequestLine
            {
                SourceLineCode = l.SourceLineCode, Kind = l.Kind, Description = l.Description, Quantity = l.Quantity,
                Unit = l.Unit, CategoryCode = l.CategoryCode, DeviceCode = l.DeviceCode, DamageReportCode = l.DamageReportCode,
                Specialization = l.Specialization
            }).ToList()
        };

    private async Task<IReadOnlyList<ProcurementSummary>> TaskSummariesAsync(ProcurementRequest request, Reader actor, CancellationToken ct)
    {
        var result = new List<ProcurementSummary>();
        foreach (var task in request.Tasks.OrderBy(t => t.Title).ThenBy(t => t.DisplayCode))
        {
            var owner = await AssignmentAsync(task, ct);
            result.Add(Summary(task) with
            {
                AssigneeAccountCode = owner?.AccountCode, AssigneeName = owner?.FullName,
                CanViewDetail = actor.Role != RoleCodes.EquipmentStaff || task.AssigneeAccountId == actor.Id
            });
        }
        return result;
    }

    private static ProcurementRequestStatus AggregateStatus(ProcurementRequest request)
    {
        if (request.Tasks.Count == 0 || request.Status is ProcurementRequestStatus.Cancelled or ProcurementRequestStatus.Completed) return request.Status;
        if (request.Tasks.Count < request.Lines.Count
            && request.Tasks.Any(t => t.TaskGroupKey?.StartsWith(ProcurementRequest.RepairLineTaskPrefix, StringComparison.Ordinal) == true))
            return ProcurementRequestStatus.InProgress;
        if (request.Tasks.All(t => t.Status == ProcurementRequestStatus.Cancelled)) return ProcurementRequestStatus.Cancelled;
        if (request.Tasks.All(t => t.Status == ProcurementRequestStatus.Completed)) return ProcurementRequestStatus.Completed;
        return request.Tasks.Any(t => t.AssigneeAccountId is not null || t.Status != ProcurementRequestStatus.Received)
            ? ProcurementRequestStatus.InProgress : ProcurementRequestStatus.Received;
    }

    private static void RequireExecutionScope(ProcurementRequest request)
    {
        if (request.Tasks.Count > 0) throw Conflict("SOURCE_TASK_REQUIRED", "Execute and assign the individual tasks of this request.");
    }
}
