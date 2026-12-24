using CSVC.UseCases.Common;
using CSVC.UseCases.History.DTOs;

namespace CSVC.UseCases.History;

public interface IActivityHistoryRepository
{
    Task<PagedResult<ActivityHistoryDto>> ListAsync(string category, HistoryQuery query, Guid actorId, bool manager, CancellationToken ct);
    Task<ActivityHistoryDto?> GetAsync(string category, Guid id, Guid actorId, bool manager, CancellationToken ct);
    Task<IReadOnlyList<string>> ActionsAsync(string category, Guid actorId, bool manager, CancellationToken ct);
}

public static class ActivityHistoryCategories
{
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "receipts", "loans", "transfers", "disposals", "exports", "export-returns",
        "purchase-requests", "purchase-tasks", "source-repair-requests", "source-repair-tasks", "repair-requests", "repair-tasks", "damage-reports",
        "repair-orders", "maintenance-orders", "maintenance-schedules", "inspections",
        "material-documents", "material-catalogs", "equipment-changes", "material-usage",
        "inventories", "inventory-results", "inventory-notifications", "settings", "inventory-policy"
    };
    public static bool ManagerOnly(string category) => category is "settings" or "inventory-policy";
}
