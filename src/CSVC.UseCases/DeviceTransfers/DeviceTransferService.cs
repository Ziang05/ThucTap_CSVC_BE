using CSVC.UseCases.Devices;
using CSVC.UseCases.DamageReports;
using CSVC.UseCases.ProcurementRequests;
using CSVC.Core.ProcurementRequests;
using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Text.RegularExpressions;
using CSVC.Core.Accounts;
using CSVC.Core.Common;
using CSVC.Core.Departments;
using CSVC.Core.DeviceTransfers;
using CSVC.Core.Devices;
using CSVC.UseCases.Abstractions;
using CSVC.UseCases.Abstractions.Persistence;
using CSVC.UseCases.Abstractions.Security;
using CSVC.UseCases.Common;
using CSVC.UseCases.DeviceTransfers.DTOs;
using CSVC.UseCases.DeviceTransfers.Models;
using CSVC.UseCases.Exceptions;

namespace CSVC.UseCases.DeviceTransfers;

public sealed partial class DeviceTransferService(
    IUnitOfWork unitOfWork, IInventoryTransaction transaction, ICurrentAccount current,
    IRequestContext requestContext, TimeProvider clock, CSVC.UseCases.Settings.IEquipmentDepartmentPolicy equipmentPolicy, CSVC.UseCases.Devices.IDeviceReservationPolicy reservations, IBusinessCodeGenerator codeGenerator, IProcurementWorkflow procurement, IRequestAssignmentPolicy assignment, IDamageSessionRepository damageSessions) : IDeviceTransferService
{
    private static readonly Regex DeviceCodePattern = new("^[A-Z0-9][A-Z0-9._/-]{0,31}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public async Task<PagedResult<DeviceTransferDto>> ListAsync(DeviceTransferListQuery query, CancellationToken ct)
    {
        var actor = await RequireActorAsync(ct);
        Validate(query);
        if (query.FromDate > query.ToDate) throw Validation("fromDate cannot be later than toDate.");
        Guid? scope = actor.RoleCode == RoleCodes.DepartmentStaff ? actor.DepartmentId : null;
        var page = await unitOfWork.DeviceTransfers.ListAsync(query, scope, actor.AccountId, ct);
        return new(page.Items.Select(ToDto).ToArray(), page.TotalCount, page.Page, page.PageSize);
    }

    public async Task<DeviceTransferDto> GetAsync(string transferCode, CancellationToken ct)
    {
        var actor = await RequireActorAsync(ct);
        var transfer = await GetScopedAsync(transferCode, actor, ct);
        return await ToDetailAsync(transfer, ct);
    }

    public async Task<DeviceTransferDto> CreateAsync(CreateDeviceTransferRequest request, CancellationToken ct)
        => await CreateCoreAsync(request, false, ct);

    // Only the procurement coordinator calls this after checking every selected task/line.
    public Task<DeviceTransferDto> CreateSelectedAsync(CreateDeviceTransferRequest request, CancellationToken ct)
        => CreateCoreAsync(request, true, ct);

    private async Task<DeviceTransferDto> CreateCoreAsync(CreateDeviceTransferRequest request, bool selectedScope, CancellationToken ct)
        => await transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireDepartmentStaffAsync(token);
            Validate(request);
            var (source, target, responsible, reason, devices, transferType) = await ValidateTransferRequestAsync(request, actor, [], token);
            var codeKind = transferType == DeviceTransferType.Recovery ? BusinessCodeKind.DeviceRecovery : BusinessCodeKind.DeviceTransfer;
            var transfer = new DeviceTransfer
            {
                TransferCode = await codeGenerator.NextAsync(codeKind, token),
                SourceDepartmentId = source.Id, TargetDepartmentId = target.Id,
                TargetResponsibleAccountId = responsible.Id, Reason = reason, CreatorAccountId = actor.AccountId,
                CreatedAt = clock.GetUtcNow(), Status = DeviceTransferStatus.PendingConfirmation, Notes = Clean(request.Notes),
                TransferType = transferType,
                Items = devices.Select(device => new DeviceTransferItem { DeviceId = device.Id }).ToList()
            };
            await unitOfWork.DeviceTransfers.AddAsync(transfer, token);
            if (!string.IsNullOrWhiteSpace(request.SourceRequestCode) && transferType != DeviceTransferType.Allocation)
                throw Validation("A purchasing request must use QTTB allocation, not inter-department transfer or recovery.");
            var sourceBindings = new List<RequestDeviceBinding>();
            foreach (var device in devices)
                sourceBindings.Add(new(request.Items.SingleOrDefault(i => NormalizeCode(i.DeviceCode) == device.DeviceCode)?.SourceLineCode ?? "", device.DeviceCode,
                    (await unitOfWork.DeviceCategories.GetByIdAsync(device.CategoryId, token))!.DisplayCode));
            await procurement.AttachAsync(request.SourceRequestCode, RequestDocumentKind.Allocation, transfer.TransferCode, target.Id, sourceBindings, actor.AccountId, token);
            await AuditAsync(transfer, actor.AccountId, "TRANSFER_CREATED", ["transferCode", "sourceDepartmentCode", "targetDepartmentCode", "targetResponsibleAccountCode", "reason", "items"],
                null, Snapshot(transfer, source.Code, target.Code, responsible.AccountCode, devices.Select(x => new { x.DeviceCode, x.Name })), token);
            if (selectedScope || !string.IsNullOrWhiteSpace(request.SourceRequestCode))
            {
                await unitOfWork.CommitAsync(token);
                await ReserveAsync(transfer, transfer.Items.ToArray(), token);
                transfer.Status = DeviceTransferStatus.Approved; transfer.Version++;
                await AuditAsync(transfer, actor.AccountId, "TRANSFER_ALLOCATION_ISSUED", ["status"], null, SnapshotStatus(transfer), token);
                await procurement.RefreshPurchaseForDocumentAsync(RequestDocumentKind.Allocation, transfer.TransferCode, actor.AccountId, token);
            }
            await unitOfWork.CommitAsync(token);
            var read = await unitOfWork.DeviceTransfers.GetByCodeAsync(transfer.TransferCode, actor.DepartmentId, actor.AccountId, token) ?? throw Missing();
            return await ToDetailAsync(read, token);
        }, ct);

    public async Task UpdateAsync(string transferCode, UpdateDeviceTransferRequest request, CancellationToken ct)
        => await transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireDepartmentStaffAsync(token);
            Validate(request);
            var transfer = await LoadForActorAsync(transferCode, actor, token);
            RequireSourceInitiation(transfer);
            await procurement.PreventLinkedEditAsync(RequestDocumentKind.Allocation, transfer.TransferCode, token);
            if (!string.IsNullOrWhiteSpace(request.SourceRequestCode) || request.Items.Any(i => i is not null && !string.IsNullOrWhiteSpace(i.SourceLineCode)))
                throw Validation("Create a new document from the source request; an existing allocation cannot acquire source bindings through editing.");
            RequireConfirmationPending(transfer);
            if (transfer.CreatorAccountId != actor.AccountId) throw Forbidden("Only the transfer creator may edit it.");
            var oldItems = await unitOfWork.DeviceTransferItems.ListTrackedForTransferAsync(transfer.Id, token);
            var oldDevices = await LoadTransferDevicesAsync(oldItems, token);
            var sourceBefore = await DepartmentCodeAsync(transfer.SourceDepartmentId, token);
            var targetBefore = await DepartmentCodeAsync(transfer.TargetDepartmentId, token);
            var responsibleBefore = await AccountCodeAsync(transfer.TargetResponsibleAccountId, token);
            var before = Snapshot(transfer, sourceBefore, targetBefore, responsibleBefore, oldDevices.Select(x => new { x.DeviceCode, x.Name }));
            var (source, target, responsible, reason, devices, transferType) = await ValidateTransferRequestAsync(request, actor, oldDevices, token);
            var retainedIds = devices.Select(x => x.Id).ToHashSet();
            foreach (var old in oldItems.Where(x => !retainedIds.Contains(x.DeviceId))) await unitOfWork.DeviceTransferItems.DeleteAsync(old, token);
            var existingIds = oldItems.Select(x => x.DeviceId).ToHashSet();
            foreach (var device in devices.Where(x => !existingIds.Contains(x.Id)))
                await unitOfWork.DeviceTransferItems.AddAsync(new DeviceTransferItem { TransferId = transfer.Id, DeviceId = device.Id }, token);
            transfer.SourceDepartmentId = source.Id;
            transfer.TargetDepartmentId = target.Id;
            transfer.TransferType = transferType;
            transfer.TargetResponsibleAccountId = responsible.Id;
            transfer.Reason = reason;
            transfer.Notes = Clean(request.Notes);
            unitOfWork.DeviceTransfers.Update(transfer);
            await AuditAsync(transfer, actor.AccountId, "TRANSFER_UPDATED", ["sourceDepartmentCode", "targetDepartmentCode", "targetResponsibleAccountCode", "reason", "items", "notes"],
                before, Snapshot(transfer, source.Code, target.Code, responsible.AccountCode, devices.Select(x => new { x.DeviceCode, x.Name })), token);
            await unitOfWork.CommitAsync(token);
            return true;
        }, ct);

    public async Task DecideAsync(string transferCode, bool approve, TransferDecisionRequest request, CancellationToken ct)
        => await transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireEquipmentAsync(token);
            Validate(request);
            var transfer = await LoadForActorAsync(transferCode, actor, token);
            if (transfer.Status != DeviceTransferStatus.PendingApproval || transfer.TransferType != DeviceTransferType.InterDepartment || transfer.ReceiverConfirmedAt is null)
                throw Conflict("INVALID_WORKFLOW_TRANSITION", "Only an inter-department transfer accepted by its receiver can be decided.");
            var items = await unitOfWork.DeviceTransferItems.ListTrackedForTransferAsync(transfer.Id, token);
            if (items.Count == 0) throw Conflict("TRANSFER_EMPTY", "A transfer must contain at least one device.");
            var before = SnapshotStatus(transfer);
            if (approve)
            {
                await ReserveAsync(transfer, items, token);
                transfer.Status = DeviceTransferStatus.Approved;
            }
            else transfer.Status = DeviceTransferStatus.Rejected;
            transfer.DecisionAccountId = actor.AccountId;
            transfer.DecidedAt = clock.GetUtcNow();
            transfer.DecisionReason = Clean(request.Reason);
            unitOfWork.DeviceTransfers.Update(transfer);
            await AuditAsync(transfer, actor.AccountId, approve ? "TRANSFER_APPROVED" : "TRANSFER_REJECTED",
                ["status", "decisionAccount", "decidedAt", "decisionReason"], before, SnapshotStatus(transfer), token);
            await unitOfWork.CommitAsync(token);
            return true;
        }, ct);

    public async Task ConfirmReceiptIntentAsync(string transferCode, bool accept, TransferDecisionRequest request, CancellationToken ct)
        => await transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireDepartmentStaffAsync(token);
            Validate(request);
            var transfer = await LoadForActorAsync(transferCode, actor, token);
            if (actor.RoleCode == RoleCodes.EquipmentStaff) await assignment.RequireDocumentAsync(RequestDocumentKind.Allocation, transfer.TransferCode, actor.AccountId, token);
            RequireSourceInitiation(transfer);
            RequireReceiver(transfer, actor);
            if (accept && transfer.TransferType == DeviceTransferType.Allocation && transfer.Status == DeviceTransferStatus.Approved
                && transfer.ReceiverConfirmedAt is null) return true;
            RequireConfirmationPending(transfer);
            var before = SnapshotStatus(transfer);
            if (accept)
            {
                if (transfer.TransferType is DeviceTransferType.Allocation or DeviceTransferType.Recovery)
                {
                    var items = await unitOfWork.DeviceTransferItems.ListTrackedForTransferAsync(transfer.Id, token);
                    await ReserveAsync(transfer, items, token);
                    transfer.Status = DeviceTransferStatus.Approved;
                }
                else transfer.Status = DeviceTransferStatus.PendingApproval;
                transfer.ReceiverConfirmedAccountId = actor.AccountId;
                transfer.ReceiverConfirmedAt = clock.GetUtcNow();
            }
            else
            {
                transfer.Status = DeviceTransferStatus.Rejected;
                transfer.ReceiverRejectedAccountId = actor.AccountId;
                transfer.ReceiverRejectedAt = clock.GetUtcNow();
                transfer.ReceiverRejectionReason = Clean(request.Reason);
            }
            unitOfWork.DeviceTransfers.Update(transfer);
            await AuditAsync(transfer, actor.AccountId, accept ? "TRANSFER_RECEIVER_CONFIRMED" : "TRANSFER_RECEIVER_REJECTED",
                ["status", "receiverConfirmedAccount", "receiverConfirmedAt", "receiverRejectedAccount", "receiverRejectedAt", "receiverRejectionReason"],
                before, SnapshotStatus(transfer), token);
            await unitOfWork.CommitAsync(token);
            await procurement.RefreshPurchaseForDocumentAsync(RequestDocumentKind.Allocation, transfer.TransferCode, actor.AccountId, token);
            return true;
        }, ct);

    private async Task ReserveAsync(DeviceTransfer transfer, IReadOnlyList<DeviceTransferItem> items, CancellationToken token)
    {
        if (items.Count == 0) throw Conflict("TRANSFER_EMPTY", "A transfer must contain at least one device.");
        var responsible = await GetTargetResponsibleAsync(transfer.TargetResponsibleAccountId, transfer.TargetDepartmentId, token);
        if (responsible.IsLock) throw Conflict("TARGET_RESPONSIBLE_UNAVAILABLE", "The target responsible account is locked.");
        var source = await unitOfWork.Departments.GetByIdAsync(transfer.SourceDepartmentId, token) ?? throw Conflict("DEPARTMENT_UNAVAILABLE", "The source department no longer exists.");
        var target = await unitOfWork.Departments.GetByIdAsync(transfer.TargetDepartmentId, token) ?? throw Conflict("DEPARTMENT_UNAVAILABLE", "The target department no longer exists.");
        if (source.Status != EntityStatus.Active || target.Status != EntityStatus.Active) throw Conflict("DEPARTMENT_UNAVAILABLE", "A transfer department is locked.");
        await transaction.LockDevicesAsync(items.Select(x => x.DeviceId).ToArray(), token);
        await procurement.RequireAllocationStockAsync(transfer.TransferCode, token);
        var devices = await LoadTransferDevicesAsync(items, token);
        if (devices.Count != items.Count) throw Conflict("DEVICE_NOT_IN_SOURCE_DEPARTMENT", "A transfer device no longer exists.");
        foreach (var device in devices)
        {
            ValidateTransferDevice(device, transfer.SourceDepartmentId, transfer.TransferType);
            await reservations.RequireAsync(device, transfer.TransferType == DeviceTransferType.Recovery, ct: token);
            var acquired = await unitOfWork.DeviceOperationHolds.TryAcquireAsync(new DeviceOperationHold
            {
                DeviceCode = device.DeviceCode, DeviceId = device.Id, OperationKind = DeviceOperationKind.Transfer,
                OperationId = transfer.Id, HeldAt = clock.GetUtcNow()
            }, token);
            if (!acquired) throw Conflict("DEVICE_BUSY", "A transfer device is already held by another operation.");
        }
    }

    public async Task HandoverCompleteAsync(string transferCode, TransferHandoverRequest request, CancellationToken ct)
        => await transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireDepartmentStaffAsync(token);
            Validate(request);
            var transfer = await LoadForActorAsync(transferCode, actor, token);
            if (actor.RoleCode == RoleCodes.EquipmentStaff) await assignment.RequireDocumentAsync(RequestDocumentKind.Allocation, transfer.TransferCode, actor.AccountId, token);
            if (transfer.Status != DeviceTransferStatus.Approved) throw Conflict("INVALID_WORKFLOW_TRANSITION", "Only an approved transfer can be completed.");
            RequireReceiver(transfer, actor);
            if (transfer.InitiationType == TransferInitiationType.EquipmentDepartment)
            {
                RequireVersion(transfer, request.Version);
                if (transfer.SourceHandoverConfirmedAt is null)
                    throw Conflict("RECOVERY_SOURCE_HANDOVER_REQUIRED", "The source department must confirm physical handover first.");
                if (request.SourceHandoverAccountCode is not null)
                    throw Validation("The source handover confirmation cannot be supplied by the receiver.");
                await RequireEquipmentTargetAsync(transfer, token);
                if (!await unitOfWork.Departments.ExistsAsync(x => x.Id == transfer.SourceDepartmentId && x.Status == EntityStatus.Active, token))
                    throw Conflict("DEPARTMENT_UNAVAILABLE", "The source department is unavailable.");
            }
            var sourceHandover = string.IsNullOrWhiteSpace(request.SourceHandoverAccountCode) ? null
                : await FindHandoverAccountAsync(request.SourceHandoverAccountCode, transfer.SourceDepartmentId, token);
            var responsible = await GetTargetResponsibleAsync(transfer.TargetResponsibleAccountId, transfer.TargetDepartmentId, token);
            if (responsible.IsLock) throw Conflict("TARGET_RESPONSIBLE_UNAVAILABLE", "The target responsible account is locked.");
            if (!await unitOfWork.Departments.ExistsAsync(x => x.Id == transfer.TargetDepartmentId && x.Status == EntityStatus.Active, token))
                throw Conflict("DEPARTMENT_UNAVAILABLE", "The receiving department is unavailable.");
            var items = await unitOfWork.DeviceTransferItems.ListTrackedForTransferAsync(transfer.Id, token);
            if (request.Items is null || request.Items.Count != items.Count || items.Count == 0)
                throw Validation("Handover must include every transfer device exactly once.");
            if (request.Items.Any(x => x is null || (x.Condition is { } condition && !Enum.IsDefined(condition))
                || x.Condition == DeviceCondition.Missing || x.Note?.Length > 1000
                || (transfer.TransferType == DeviceTransferType.Recovery && x.Condition is null)))
                throw Validation("Handover item condition or note is invalid.");
            var codes = request.Items.Select(x => NormalizeCode(x.DeviceCode)).ToArray();
            if (codes.Distinct(StringComparer.Ordinal).Count() != codes.Length || codes.Any(x => !DeviceCodePattern.IsMatch(x)))
                throw Validation("Handover contains duplicate or invalid device codes.");
            await transaction.LockDevicesAsync(items.Select(x => x.DeviceId), token);
            var devices = await LoadTransferDevicesAsync(items, token);
            var devicesById = devices.ToDictionary(x => x.Id);
            var actualCodes = items.Select(x => devicesById.TryGetValue(x.DeviceId, out var d) ? d.DeviceCode : "").ToHashSet(StringComparer.Ordinal);
            if (actualCodes.Contains("") || !actualCodes.SetEquals(codes)) throw Validation("Handover must include every transfer device exactly once.");
            var requestByCode = request.Items.ToDictionary(x => NormalizeCode(x.DeviceCode), StringComparer.Ordinal);
            var sourceCode = await DepartmentCodeAsync(transfer.SourceDepartmentId, token);
            var targetCode = await DepartmentCodeAsync(transfer.TargetDepartmentId, token);
            var responsibleCode = await AccountCodeAsync(transfer.TargetResponsibleAccountId, token);
            var before = Snapshot(transfer, sourceCode, targetCode, responsibleCode,
                items.Select(x => new { deviceCode = devicesById[x.DeviceId].DeviceCode, x.ConditionAtHandover, x.HandoverNote }));
            foreach (var item in items)
            {
                var device = devicesById[item.DeviceId];
                ValidateTransferDevice(device, transfer.SourceDepartmentId, transfer.TransferType);
                await reservations.RequireAsync(device, transfer.TransferType == DeviceTransferType.Recovery, DeviceOperationKind.Transfer, transfer.Id, token);
                var input = requestByCode[device.DeviceCode];
                var receivedCondition = input.Condition ?? DeviceCondition.Good;
                item.ConditionAtHandover = receivedCondition;
                item.HandoverNote = Clean(input.Note);
                var previousUseState = device.UseState;
                device.DepartmentId = transfer.TargetDepartmentId;
                device.UseState = transfer.TransferType == DeviceTransferType.Recovery ? DeviceUseState.InStorage : DeviceUseState.InUse;
                device.AreaId = null;
                device.ResponsibleAccountId = transfer.TargetResponsibleAccountId;
                device.Condition = await damageSessions.PreserveOpenDamageAsync(device.Id, receivedCondition, token);
                unitOfWork.DeviceTransferItems.Update(item);
                unitOfWork.Devices.Update(device);
                await unitOfWork.DeviceHistories.AddAsync(new DeviceHistory
                {
                    RequestId = requestContext.RequestId, ActorAccountId = actor.AccountId, DeviceId = device.Id,
                    ActionCode = (transfer.TransferType == DeviceTransferType.Recovery ? "DEVICE_RECOVERY_COMPLETED_" : "DEVICE_TRANSFER_COMPLETED_") + device.DeviceCode, Outcome = AuditOutcome.Success,
                    OccurredAt = clock.GetUtcNow(), ChangedFields = "[\"departmentCode\",\"areaCode\",\"responsibleAccountCode\",\"condition\",\"useState\"]",
                    BeforeData = JsonSerializer.Serialize(new { device.DeviceCode, departmentCode = sourceCode, useState = previousUseState.ToString() }),
                    AfterData = JsonSerializer.Serialize(new { device.DeviceCode, departmentCode = targetCode, responsibleAccountCode = responsibleCode, condition = device.Condition.ToString(), useState = device.UseState.ToString(), transferCode = transfer.TransferCode, transferType = transfer.TransferType.ToString() })
                }, token);
                if (!await unitOfWork.DeviceOperationHolds.ReleaseAsync(device.DeviceCode, DeviceOperationKind.Transfer, transfer.Id, token))
                    throw Conflict("DEVICE_BUSY", "The transfer no longer owns a device reservation.");
            }
            transfer.SourceHandoverAccountId = transfer.InitiationType == TransferInitiationType.EquipmentDepartment
                ? transfer.SourceHandoverConfirmedByAccountId : sourceHandover?.Id;
            transfer.TargetHandoverAccountId = actor.AccountId;
            transfer.CompletedAt = clock.GetUtcNow();
            if (transfer.TransferType == DeviceTransferType.Allocation && transfer.ReceiverConfirmedAt is null)
            {
                transfer.ReceiverConfirmedAccountId = actor.AccountId;
                transfer.ReceiverConfirmedAt = transfer.CompletedAt;
            }
            transfer.Status = DeviceTransferStatus.Completed;
            unitOfWork.DeviceTransfers.Update(transfer);
            await AuditAsync(transfer, actor.AccountId, "TRANSFER_COMPLETED", ["status", "sourceHandoverAccount", "targetHandoverAccount", "completedAt", "items"],
                before, Snapshot(transfer, sourceCode, targetCode, responsibleCode,
                    request.Items.Select(x => new { deviceCode = NormalizeCode(x.DeviceCode), condition = (x.Condition ?? DeviceCondition.Good).ToString(), note = Clean(x.Note) })), token);
            await unitOfWork.CommitAsync(token);
            await procurement.RefreshPurchaseForDocumentAsync(RequestDocumentKind.Allocation, transfer.TransferCode, actor.AccountId, token);
            return true;
        }, ct);

    public async Task CancelAsync(string transferCode, CancellationToken ct, TransferDecisionRequest? request = null)
        => await transaction.ExecuteAsync(async token =>
        {
            var actor = await RequireActorAsync(token);
            var transfer = await LoadForActorAsync(transferCode, actor, token);
            var linkedToSource = actor.RoleCode == RoleCodes.EquipmentStaff && await assignment.RequireDocumentAsync(RequestDocumentKind.Allocation, transfer.TransferCode, actor.AccountId, token);
            if (transfer.InitiationType == TransferInitiationType.EquipmentDepartment)
            {
                await RequireEquipmentCreatorAsync(transfer, actor, token);
                if (request is null) throw Validation("Version and cancellation reason are required.");
                Validate(request); RequireVersion(transfer, request.Version);
                if (Clean(request.Reason) is null) throw Validation("A cancellation reason is required.");
                RequireConfirmationPending(transfer);
            }
            else
            {
                if (!RoleCodes.CanActAsDepartmentStaff(actor.RoleCode)) throw Forbidden("Only staff may cancel this transfer.");
                await equipmentPolicy.RequireMemberAsync(actor.RoleCode, actor.DepartmentId, token);
                if (transfer.Status is not (DeviceTransferStatus.PendingConfirmation or DeviceTransferStatus.PendingApproval)
                    && !(linkedToSource && transfer.Status == DeviceTransferStatus.Approved && transfer.SourceHandoverConfirmedAt is null))
                    throw Conflict("INVALID_WORKFLOW_TRANSITION", "Only a transfer awaiting confirmation or approval can be cancelled.");
                if ((!linkedToSource && transfer.CreatorAccountId != actor.AccountId) || actor.DepartmentId != transfer.SourceDepartmentId)
                    throw Forbidden("Only the creator in the source department may cancel it.");
            }
            var before = SnapshotStatus(transfer);
            transfer.Status = DeviceTransferStatus.Cancelled;
            foreach (var item in await unitOfWork.DeviceTransferItems.ListTrackedForTransferAsync(transfer.Id, token))
            {
                var device = (await unitOfWork.Devices.GetByIdAsync(item.DeviceId, token))!;
                await unitOfWork.DeviceOperationHolds.ReleaseAsync(device.DeviceCode, DeviceOperationKind.Transfer, transfer.Id, token);
            }
            unitOfWork.DeviceTransfers.Update(transfer);
            await AuditAsync(transfer, actor.AccountId, "TRANSFER_CANCELLED", ["status"], before,
                JsonSerializer.Serialize(new { state = SnapshotStatus(transfer), reason = Clean(request?.Reason) }), token);
            await procurement.RefreshPurchaseForDocumentAsync(RequestDocumentKind.Allocation, transfer.TransferCode, actor.AccountId, token);
            return true;
        }, ct);

    public async Task<PagedResult<DeviceTransferHistoryDto>> HistoryAsync(string transferCode, DeviceTransferHistoryQuery query, CancellationToken ct)
    {
        var actor = await RequireActorAsync(ct);
        Validate(query);
        var transfer = await GetScopedAsync(transferCode, actor, ct);
        var page = await unitOfWork.DeviceTransferHistories.ListForTransferAsync(transfer.Id, query, ct);
        return new(page.Items.Select(x => new DeviceTransferHistoryDto(x.ActionCode, x.Outcome.ToString(), x.OccurredAt,
            x.ActorAccountCode, x.ActorFullName, x.ReasonCode,
            actor.RoleCode == RoleCodes.DepartmentStaff ? null : x.ChangedFields,
            actor.RoleCode == RoleCodes.DepartmentStaff ? null : x.BeforeData,
            actor.RoleCode == RoleCodes.DepartmentStaff ? null : x.AfterData)).ToArray(), page.TotalCount, page.Page, page.PageSize);
    }

    private async Task<(Department Source, Department Target, Account Responsible, string Reason, List<Device> Devices, DeviceTransferType TransferType)> ValidateTransferRequestAsync(
        CreateDeviceTransferRequest request, Actor actor, IReadOnlyList<Device> existingDevices, CancellationToken ct, bool equipmentInitiated = false)
    {
        if (string.IsNullOrWhiteSpace(request.SourceDepartmentCode) || string.IsNullOrWhiteSpace(request.TargetDepartmentCode)
            || string.IsNullOrWhiteSpace(request.TargetResponsibleAccountCode) || string.IsNullOrWhiteSpace(request.Reason))
            throw Validation("Source, target, target responsible account and reason are required.");
        if (request.Items is null || request.Items.Count is < 1 or > 200) throw Validation("A transfer must contain between 1 and 200 devices.");
        var source = await FindByCodeAsync(unitOfWork.Departments, request.SourceDepartmentCode, x => x.Code, "DEPARTMENT_NOT_FOUND", ct);
        var target = await FindByCodeAsync(unitOfWork.Departments, request.TargetDepartmentCode, x => x.Code, "DEPARTMENT_NOT_FOUND", ct);
        if (source.Id == target.Id) throw Validation("Source and target departments must be different.");
        if (source.Status != EntityStatus.Active || target.Status != EntityStatus.Active) throw Conflict("DEPARTMENT_UNAVAILABLE", "Both transfer departments must be active.");
        if (!equipmentInitiated && actor.DepartmentId != source.Id) throw Forbidden("Only the source department may create a transfer.");
        var equipmentDepartmentId = await equipmentPolicy.RequireConfiguredAsync(ct);
        var transferType = ResolveTransferType(source.Id, target.Id, equipmentDepartmentId);
        if (equipmentInitiated && (transferType != DeviceTransferType.Recovery || target.Id != actor.DepartmentId
            || actor.RoleCode is not (RoleCodes.EquipmentManager or RoleCodes.EquipmentStaff)))
            throw Forbidden("Only configured equipment staff or managers may initiate a recovery order.");
        var responsible = await FindByCodeAsync(unitOfWork.Accounts, request.TargetResponsibleAccountCode, x => x.AccountCode, "TARGET_RESPONSIBLE_NOT_FOUND", ct);
        if (responsible.IsLock) throw Conflict("TARGET_RESPONSIBLE_UNAVAILABLE", "The target responsible account is locked.");
        var responsibleProfile = await unitOfWork.UserProfiles.GetByIdAsync(responsible.UserProfileId, ct);
        if (responsibleProfile?.DepartmentId != target.Id) throw Validation("Target responsible account must belong to the target department.");
        var reason = TextNormalization.Name(request.Reason);
        if (reason.Length == 0) throw Validation("Reason is required.");
        var existingByCode = existingDevices.ToDictionary(x => x.DeviceCode, StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var devices = new List<Device>(request.Items.Count);
        foreach (var item in request.Items)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.DeviceCode)) throw Validation("Every transfer item requires a deviceCode.");
            var code = NormalizeCode(item.DeviceCode);
            if (!DeviceCodePattern.IsMatch(code)) throw Validation("Device code format is invalid.");
            if (!seen.Add(code)) throw Validation("A transfer cannot contain duplicate device codes.");
            var device = existingByCode.GetValueOrDefault(code)
                ?? await unitOfWork.Devices.FirstOrDefaultAsync(x => x.DeviceCode == code, ct)
                ?? throw new UseCaseException(FailureKind.NotFound, "DEVICE_NOT_FOUND", "A requested device was not found.");
            ValidateTransferDevice(device, source.Id, transferType);
            if (transferType == DeviceTransferType.Allocation)
                await procurement.PrepareStockAllocationAsync(request.SourceRequestCode, item.SourceLineCode ?? "", device, target.Id, actor.AccountId, ct);
            await reservations.RequireAsync(device, transferType == DeviceTransferType.Recovery, ct: ct);
            devices.Add(device);
        }
        if (devices.Count > 200) throw Validation("A transfer supports at most 200 selected devices.");
        return (source, target, responsible, reason, devices, transferType);
    }

    private async Task<List<Device>> LoadTransferDevicesAsync(IEnumerable<DeviceTransferItem> items, CancellationToken ct)
    {
        var result = new List<Device>();
        foreach (var item in items)
        {
            var device = await unitOfWork.Devices.FirstOrDefaultTrackedAsync(x => x.Id == item.DeviceId, ct);
            if (device is not null) result.Add(device);
        }
        return result;
    }

    private async Task<Account> GetTargetResponsibleAsync(Guid accountId, Guid targetDepartmentId, CancellationToken ct)
    {
        var account = await unitOfWork.Accounts.GetByIdAsync(accountId, ct) ?? throw Conflict("TARGET_RESPONSIBLE_UNAVAILABLE", "The target responsible account no longer exists.");
        var profile = await unitOfWork.UserProfiles.GetByIdAsync(account.UserProfileId, ct);
        if (profile?.DepartmentId != targetDepartmentId) throw Conflict("TARGET_RESPONSIBLE_UNAVAILABLE", "The target responsible account no longer belongs to the target department.");
        return account;
    }

    private async Task<Account> FindHandoverAccountAsync(string accountCode, Guid departmentId, CancellationToken ct)
    {
        var account = await FindByCodeAsync(unitOfWork.Accounts, accountCode, x => x.AccountCode, "HANDOVER_ACCOUNT_NOT_FOUND", ct);
        var profile = await unitOfWork.UserProfiles.GetByIdAsync(account.UserProfileId, ct);
        var role = await unitOfWork.Roles.GetByIdAsync(account.RoleId, ct);
        if (account.IsLock || profile?.DepartmentId != departmentId || !RoleCodes.CanActAsDepartmentStaff(role?.Code))
            throw Validation("Handover accounts must be active department or equipment staff members of their respective departments.");
        return account;
    }

    private static DeviceTransferType ResolveTransferType(Guid source, Guid target, Guid equipmentDepartment)
        => source == equipmentDepartment ? DeviceTransferType.Allocation
            : target == equipmentDepartment ? DeviceTransferType.Recovery : DeviceTransferType.InterDepartment;

    private static void RequireReceiver(DeviceTransfer transfer, Actor actor)
    {
        if (actor.DepartmentId != transfer.TargetDepartmentId) throw Missing();
        if (transfer.TransferType == DeviceTransferType.Recovery && actor.RoleCode != RoleCodes.EquipmentStaff)
            throw Forbidden("Only equipment staff in the receiving equipment department may accept and complete recovery.");
    }

    private static void ValidateTransferDevice(Device device, Guid sourceDepartmentId, DeviceTransferType transferType)
    {
        DeviceLifecycle.RequireNotDisposed(device.DisposedAt);
        if (device.Quantity != 1) throw Conflict("DEVICE_NOT_RECEIVED", "The device has not been received yet.");
        if (device.DepartmentId != sourceDepartmentId) throw Conflict("DEVICE_NOT_IN_SOURCE_DEPARTMENT", "Every device must still belong to the source department.");
        if (device.Condition != DeviceCondition.Good && !(transferType == DeviceTransferType.Recovery && device.Condition == DeviceCondition.Damaged))
            throw Conflict("DEVICE_NOT_AVAILABLE", "Only good devices may be transferred; recovery also accepts damaged devices.");
    }

    private async Task<Actor> RequireActorAsync(CancellationToken ct)
    {
        if (current.AccountId is not { } id || current.SessionId is not { } sessionId) throw Unauthorized();
        var account = await unitOfWork.Accounts.FirstOrDefaultAsync(x => x.Id == id && !x.IsLock, ct);
        var session = await unitOfWork.AuthSessions.FirstOrDefaultAsync(x => x.Id == sessionId && x.AccountId == id && x.IsActive && x.ExpiresAt > clock.GetUtcNow(), ct);
        if (account is null || session is null) throw Unauthorized();
        var role = await unitOfWork.Roles.GetByIdAsync(account.RoleId, ct);
        if (role?.Code is not (RoleCodes.EquipmentManager or RoleCodes.EquipmentStaff or RoleCodes.DepartmentStaff)) throw Forbidden("Transfer access is not permitted.");
        var profile = await unitOfWork.UserProfiles.GetByIdAsync(account.UserProfileId, ct) ?? throw Unauthorized();
        return new(id, role.Code, profile.DepartmentId);
    }

    private async Task<Actor> RequireDepartmentStaffAsync(CancellationToken ct)
    {
        var actor = await RequireActorAsync(ct);
        if (!RoleCodes.CanActAsDepartmentStaff(actor.RoleCode)) throw Forbidden("Only department or equipment staff may perform this action.");
        await equipmentPolicy.RequireMemberAsync(actor.RoleCode, actor.DepartmentId, ct);
        return actor;
    }

    private async Task<Actor> RequireEquipmentAsync(CancellationToken ct)
    {
        var actor = await RequireActorAsync(ct);
        if (actor.RoleCode is not (RoleCodes.EquipmentManager or RoleCodes.EquipmentStaff)) throw Forbidden("Only QTTB may decide transfer requests.");
        await equipmentPolicy.RequireMemberAsync(actor.RoleCode, actor.DepartmentId, ct);
        return actor;
    }

    private async Task<DeviceTransferReadModel> GetScopedAsync(string code, Actor actor, CancellationToken ct)
        => await unitOfWork.DeviceTransfers.GetByCodeAsync(NormalizeCode(code), actor.RoleCode == RoleCodes.DepartmentStaff ? actor.DepartmentId : null,
            actor.AccountId, ct) ?? throw Missing();

    private async Task<DeviceTransferDto> ToDetailAsync(DeviceTransferReadModel read, CancellationToken ct)
    {
        var items = await unitOfWork.DeviceTransferItems.ListForTransferAsync(read.Id, ct);
        return ToDto(read) with { Items = items.Select(x => new DeviceTransferItemDto(x.DeviceCode, x.Name, x.CategoryCode, x.CategoryName,
            x.ConditionAtHandover, x.HandoverNote, x.CurrentCondition) { ConditionAtSourceHandover = x.ConditionAtSourceHandover, SourceHandoverNote = x.SourceHandoverNote }).ToArray() };
    }

    private static DeviceTransferDto ToDto(DeviceTransferReadModel x)
        => new(x.TransferCode, x.SourceDepartmentCode, x.SourceDepartmentName, x.TargetDepartmentCode, x.TargetDepartmentName,
            x.TargetResponsibleAccountCode, x.TargetResponsibleFullName, x.Reason, x.Status, x.CreatorAccountCode, x.CreatedAt,
            x.DecisionAccountCode, x.DecidedAt, x.DecisionReason, x.SourceHandoverAccountCode, x.TargetHandoverAccountCode,
            x.CompletedAt, x.Notes, x.ItemCount, x.Version, TransferType: x.TransferType,
            ReceiverConfirmedAccountCode: x.ReceiverConfirmedAccountCode, ReceiverConfirmedAt: x.ReceiverConfirmedAt,
            ReceiverRejectedAccountCode: x.ReceiverRejectedAccountCode, ReceiverRejectedAt: x.ReceiverRejectedAt,
            ReceiverRejectionReason: x.ReceiverRejectionReason)
        { InitiationType = x.InitiationType, SourceAcceptedByAccountCode = x.SourceAcceptedByAccountCode, SourceAcceptedAt = x.SourceAcceptedAt,
          SourceRejectedByAccountCode = x.SourceRejectedByAccountCode, SourceRejectedAt = x.SourceRejectedAt, SourceRejectionReason = x.SourceRejectionReason,
          SourceHandoverConfirmedByAccountCode = x.SourceHandoverConfirmedByAccountCode, SourceHandoverConfirmedAt = x.SourceHandoverConfirmedAt };

    private Task AuditAsync(DeviceTransfer transfer, Guid actor, string action, IReadOnlyList<string> fields, string? before, string after, CancellationToken ct)
        => unitOfWork.DeviceTransferHistories.AddAsync(new DeviceTransferHistory
        {
            RequestId = requestContext.RequestId, ActorAccountId = actor, TransferId = transfer.Id, ActionCode = action,
            Outcome = AuditOutcome.Success, OccurredAt = clock.GetUtcNow(), ChangedFields = JsonSerializer.Serialize(fields),
            BeforeData = before, AfterData = after
        }, ct);

    private async Task<T> FindByCodeAsync<T>(IRepository<T> repository, string code, System.Linq.Expressions.Expression<Func<T, string>> selector, string errorCode, CancellationToken ct) where T : class
    {
        if (string.IsNullOrWhiteSpace(code)) throw Validation("A required code is missing.");
        var value = code.Trim().ToLowerInvariant();
        var body = System.Linq.Expressions.Expression.Equal(System.Linq.Expressions.Expression.Call(selector.Body, typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!), System.Linq.Expressions.Expression.Constant(value));
        return await repository.FirstOrDefaultAsync(System.Linq.Expressions.Expression.Lambda<Func<T, bool>>(body, selector.Parameters[0]), ct)
            ?? throw new UseCaseException(FailureKind.NotFound, errorCode, "The selected related record was not found.");
    }

    private async Task<string> DepartmentCodeAsync(Guid id, CancellationToken ct)
        => (await unitOfWork.Departments.GetByIdAsync(id, ct))?.Code ?? "";
    private async Task<string> AccountCodeAsync(Guid id, CancellationToken ct)
        => (await unitOfWork.Accounts.GetByIdAsync(id, ct))?.AccountCode ?? "";
    private static string Snapshot(DeviceTransfer transfer, string sourceCode, string targetCode, string responsibleCode, IEnumerable<object> items)
        => JsonSerializer.Serialize(new { transfer.TransferCode, initiationType = transfer.InitiationType.ToString(), sourceCode, targetCode, responsibleCode, transfer.Reason, transfer.Notes, transferType = transfer.TransferType.ToString(), items });
    private static string SnapshotStatus(DeviceTransfer transfer)
        => JsonSerializer.Serialize(new { transfer.TransferCode, status = transfer.Status.ToString(), initiationType = transfer.InitiationType.ToString(), transfer.SourceAcceptedByAccountId, transfer.SourceAcceptedAt, transfer.SourceRejectedByAccountId, transfer.SourceRejectedAt, transfer.SourceRejectionReason, transfer.SourceHandoverConfirmedByAccountId, transfer.SourceHandoverConfirmedAt, transferType = transfer.TransferType.ToString(), transfer.DecisionReason, transfer.DecidedAt, transfer.CompletedAt, transfer.ReceiverConfirmedAccountId, transfer.ReceiverConfirmedAt, transfer.ReceiverRejectedAccountId, transfer.ReceiverRejectedAt, transfer.ReceiverRejectionReason });
    private static void RequireConfirmationPending(DeviceTransfer transfer)
    {
        if (transfer.Status != DeviceTransferStatus.PendingConfirmation) throw Conflict("INVALID_WORKFLOW_TRANSITION", "Only a transfer awaiting receiver confirmation can be changed or confirmed.");
    }
    private static string NormalizeCode(string code) => code.Trim().ToUpperInvariant();
    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : TextNormalization.Name(value);
    private static void Validate(object request)
    {
        if (!Validator.TryValidateObject(request, new ValidationContext(request), [], true)) throw Validation("Request validation failed.");
    }
    private static UseCaseException Unauthorized() => new(FailureKind.Unauthorized, "AUTHENTICATION_REQUIRED", "A valid session is required.");
    private static UseCaseException Forbidden(string message) => new(FailureKind.Forbidden, "WORKFLOW_ACTION_FORBIDDEN", message);
    private static UseCaseException Missing() => new(FailureKind.NotFound, "TRANSFER_NOT_FOUND", "Transfer was not found.");
    private static UseCaseException Validation(string message) => new(FailureKind.Validation, "VALIDATION_FAILED", message);
    private static UseCaseException Conflict(string code, string message) => new(FailureKind.Conflict, code, message);
    private sealed record Actor(Guid AccountId, string RoleCode, Guid DepartmentId);
}
