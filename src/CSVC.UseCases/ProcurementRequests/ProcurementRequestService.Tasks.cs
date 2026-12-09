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
                var task = new ProcurementRequest
                {
                    DisplayCode = CSVC.UseCases.Common.FeatureCode.New("TASK"), ParentRequestId = request.Id,
                    TaskGroupKey = Guid.NewGuid().ToString("N"), Source = request.Source, ExternalCode = request.ExternalCode,
                    RequestType = request.RequestType, Title = plan.Title.Trim(), RequestingDepartmentCode = request.RequestingDepartmentCode,
                    Contact = request.Contact, ContractReference = request.ContractReference, SupplierReference = request.SupplierReference,
                    Notes = request.Notes, SourceStatus = request.SourceStatus, SourceCreatedAt = request.SourceCreatedAt,
                    SourceUpdatedAt = request.SourceUpdatedAt, ReceivedAt = clock.GetUtcNow(), SourceVersion = request.SourceVersion,
                    WorkflowVersion = request.WorkflowVersion, Status = ProcurementRequestStatus.Received,
                    AssigneeAccountId = request.AssigneeAccountId, AssignedByAccountId = request.AssignedByAccountId, AssignedAt = request.AssignedAt,
                    Lines = request.Lines.Where(l => selected.Contains(l.SourceLineCode)).Select(l => new ProcurementRequestLine
                    {
                        SourceLineCode = l.SourceLineCode, Kind = l.Kind, Description = l.Description, Quantity = l.Quantity,
                        Unit = l.Unit, CategoryCode = l.CategoryCode, DeviceCode = l.DeviceCode, DamageReportCode = l.DamageReportCode,
                        Specialization = l.Specialization
                    }).ToList()
                };
                request.Tasks.Add(task);
                await AuditAsync(task, actor.Id, "TASK_CREATED", "Received", request.DisplayCode, token);
            }
            request.AssigneeAccountId = null; request.AssignedByAccountId = null; request.AssignedAt = null;
            request.Version++;
            await CommandEventAsync(request, input.RequestId, actor.Id, hash, "REQUEST_SPLIT", "Split",
                request.Tasks.Select(t => new { t.DisplayCode, t.Title, sourceLineCodes = t.Lines.Select(l => l.SourceLineCode) }).ToArray(), token);
            return true;
        }, ct);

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
        if (request.Tasks.Count == 0) return request.Status;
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
