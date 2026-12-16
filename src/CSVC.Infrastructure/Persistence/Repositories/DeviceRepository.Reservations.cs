using CSVC.Core.DeviceDisposals;
using CSVC.Core.DeviceLoans;
using CSVC.Core.DeviceTransfers;
using CSVC.Core.Devices;
using CSVC.Core.ServiceOrders;
using CSVC.UseCases.Devices.DTOs;
using Microsoft.EntityFrameworkCore;

namespace CSVC.Infrastructure.Persistence.Repositories;

public sealed partial class DeviceRepository
{
    private sealed record ReservationRow(Guid DeviceId, DeviceReservationType? Type, string? Code, DateTimeOffset HeldAt,
        string? State, bool SourceInitiatedRecovery)
    {
        public DeviceReservationDto ToDto() => Code is { } code && Type is { } type
            ? DeviceReservationDto.ForDocument(type, code, HeldAt, State, SourceInitiatedRecovery)
            : new(null, null, null, null, null);
    }

    public async Task<ILookup<Guid, DeviceReservationDto>> ListReservationsAsync(Guid[] deviceIds, Guid? departmentScope,
        Guid accountId, bool canViewServiceOrders, bool canViewAllDisposals, CancellationToken ct = default)
    {
        var operations = await (from hold in _context.DeviceOperationHolds.AsNoTracking()
            where hold.DeviceId.HasValue && deviceIds.Contains(hold.DeviceId.Value)
            join receipt in _context.DeviceReceipts on new { hold.OperationId, hold.OperationKind }
                equals new { OperationId = receipt.Id, OperationKind = DeviceOperationKind.Receipt } into receipts
            from receipt in receipts.DefaultIfEmpty()
            join loan in _context.DeviceLoans on new { hold.OperationId, hold.OperationKind }
                equals new { OperationId = loan.Id, OperationKind = DeviceOperationKind.Loan } into loans
            from loan in loans.DefaultIfEmpty()
            join transfer in _context.DeviceTransfers on new { hold.OperationId, hold.OperationKind }
                equals new { OperationId = transfer.Id, OperationKind = DeviceOperationKind.Transfer } into transfers
            from transfer in transfers.DefaultIfEmpty()
            join service in _context.ServiceOrders on new { hold.OperationId, hold.OperationKind }
                equals new { OperationId = service.Id, OperationKind = DeviceOperationKind.ServiceOrder } into services
            from service in services.DefaultIfEmpty()
            join disposal in _context.DeviceDisposals on new { hold.OperationId, hold.OperationKind }
                equals new { OperationId = disposal.Id, OperationKind = DeviceOperationKind.Disposal } into disposals
            from disposal in disposals.DefaultIfEmpty()
            select new ReservationRow(hold.DeviceId!.Value,
                receipt != null ? DeviceReservationType.Receipt
                : loan != null ? DeviceReservationType.Loan
                : transfer != null ? transfer.TransferType == DeviceTransferType.Recovery ? DeviceReservationType.Recovery
                    : transfer.TransferType == DeviceTransferType.Allocation ? DeviceReservationType.Allocation : DeviceReservationType.Transfer
                : service != null ? service.OrderType == ServiceOrderType.Maintenance ? DeviceReservationType.Maintenance : DeviceReservationType.Repair
                : disposal != null ? DeviceReservationType.Disposal
                : null,
                receipt != null && departmentScope == null ? receipt.ReceiptCode
                : loan != null && (departmentScope == null || loan.BorrowerDepartmentId == departmentScope || loan.LenderDepartmentId == departmentScope) ? loan.LoanCode
                : transfer != null && (departmentScope == null || transfer.SourceDepartmentId == departmentScope
                    || transfer.TargetDepartmentId == departmentScope || transfer.CreatorAccountId == accountId) ? transfer.TransferCode
                : service != null && canViewServiceOrders && (!service.IsPrivate || service.CreatedByAccountId == accountId) ? service.DisplayCode
                : disposal != null && canViewServiceOrders && (canViewAllDisposals || disposal.CreatedByAccountId == accountId)
                    ? disposal.DisposalCode
                : null,
                hold.HeldAt,
                receipt != null ? "AwaitingReceipt"
                : loan != null ? loan.Status == DeviceLoanStatus.PendingReturnConfirmation ? "AwaitingLoanReturn"
                    : loan.Status == DeviceLoanStatus.OnLoan ? "OnLoan" : "AwaitingHandover"
                : transfer != null ? transfer.SourceHandoverConfirmedAt != null ? "AwaitingReceipt" : "AwaitingHandover"
                : service != null ? "InProgress"
                : disposal != null ? disposal.Status == DeviceDisposalStatus.PendingApproval ? "PendingApproval" : "AwaitingDisposal" : null,
                transfer != null && transfer.InitiationType == TransferInitiationType.SourceDepartment)).ToListAsync(ct);

        var serviceHolds = await (from hold in _context.Set<ServiceOrderDeviceHold>().AsNoTracking()
            where deviceIds.Contains(hold.DeviceId)
            join order in _context.ServiceOrders on hold.ServiceOrderId equals order.Id
            select new ReservationRow(hold.DeviceId,
                order.OrderType == ServiceOrderType.Maintenance ? DeviceReservationType.Maintenance : DeviceReservationType.Repair,
                canViewServiceOrders && (!order.IsPrivate || order.CreatedByAccountId == accountId) ? order.DisplayCode : null,
                hold.HeldAt, "InProgress", false)).ToListAsync(ct);

        var exportHolds = await (from guard in _context.Set<ExportDeviceGuard>().AsNoTracking()
            where deviceIds.Contains(guard.DeviceId)
            join line in _context.ExportSlipItems on guard.ExportSlipItemId equals line.Id
            join slip in _context.ExportSlips on line.ExportSlipId equals slip.Id
            select new ReservationRow(guard.DeviceId, DeviceReservationType.Export, canViewServiceOrders ? slip.DisplayCode : null,
                guard.AcquiredAt, guard.GuardState == ExportGuardState.AwaitingReturn ? "AwaitingReturn" : "HeldForExport", false)).ToListAsync(ct);

        return operations.Concat(serviceHolds).Concat(exportHolds)
            .OrderBy(row => row.Code is null).ThenBy(row => row.HeldAt)
            .DistinctBy(row => (row.DeviceId, row.Code is null ? null : row.Type, row.Code))
            .ToLookup(row => row.DeviceId, row => row.ToDto());
    }
}
