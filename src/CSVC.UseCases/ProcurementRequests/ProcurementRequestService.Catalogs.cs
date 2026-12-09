using CSVC.Core.Common;
using CSVC.Core.Materials;
using CSVC.Core.ProcurementRequests;
using CSVC.UseCases.Abstractions.Persistence;

namespace CSVC.UseCases.ProcurementRequests;

public sealed partial class ProcurementRequestService
{
    public Task<int> ResolveCatalogsAsync(string code, ResolveRequestCatalogs input, CancellationToken ct)
        => transaction.ExecuteAsync(async token =>
        {
            var actor = await ReadActorAsync(token); Validate(input);
            if (input.RequestId == Guid.Empty) throw Invalid("A requestId is required.");
            var request = await requests.GetAsync(code, true, token) ?? throw Missing();
            RequireVisible(request, actor);
            await assignment.RequireAsync(code, actor.Id, token);
            var hash = CommandHash(request.DisplayCode, input);
            if (await ReplayCommandAsync(request, input.RequestId, actor.Id, hash, token)) return request.Version;
            await EditableAsync(code, input.Version, token);
            RequireStockPurchase(request);
            if (request.RequiresReview || request.MappingIssue is not null) throw Conflict("SOURCE_REQUEST_NOT_READY", "Resolve source changes first.");
            if (input.Lines.Any(l => l is null) || input.Lines.Select(l => BusinessCode.Normalize(l.SourceLineCode)).Distinct().Count() != input.Lines.Count)
                throw Invalid("Resolve each source line once.");
            var documents = await workflow.DocumentsAsync(request, token);
            if (request.StockPlanConfirmedAt is not null)
                throw Conflict("SOURCE_FULFILLMENT_IN_USE", "Catalogs are fixed by the confirmed stock plan; synchronize catalogs before planning fulfillment.");
            foreach (var binding in input.Lines)
            {
                Validate(binding);
                var line = request.Lines.SingleOrDefault(l => l.SourceLineCode == BusinessCode.Normalize(binding.SourceLineCode)) ?? throw Invalid("Unknown source line.");
                if (documents.Where(d => d.Open || d.Executed).Any(d => d.Bindings.Any(b => b.SourceLineCode == line.SourceLineCode)
                    || (d.MaterialBindings?.Any(b => b.SourceLineCode == line.SourceLineCode) ?? false)))
                    throw Conflict("SOURCE_DOCUMENTS_EXIST", "Catalogs already used by documents cannot be changed.");
                var categoryCode = BusinessCode.Normalize(binding.CategoryCode);
                var materialCode = BusinessCode.Normalize(binding.MaterialCode);
                if (line.Kind == ProcurementLineKind.Equipment)
                {
                    if (categoryCode is null || materialCode is not null || !await uow.DeviceCategories.ExistsAsync(c => c.DisplayCode == categoryCode && c.Status == EntityStatus.Active, token))
                        throw Invalid("Choose an active device category.");
                    line.CategoryCode = categoryCode;
                }
                else if (line.Kind == ProcurementLineKind.Material)
                {
                    if (materialCode is null || categoryCode is not null) throw Invalid("Choose an active material catalog.");
                    var item = await materialCatalog.FirstOrDefaultAsync(m => m.Code == materialCode && m.Status == EntityStatus.Active, token) ?? throw Invalid("Choose an active material catalog.");
                    var unit = await materialUnits.GetByIdAsync(item.UnitId, token);
                    if (unit is null || unit.Status != EntityStatus.Active || !(string.Equals(line.Unit.Trim(), unit.Code, StringComparison.OrdinalIgnoreCase) || string.Equals(line.Unit.Trim(), unit.Name, StringComparison.OrdinalIgnoreCase)))
                        throw Invalid("The material unit must match the request unit.");
                }
                else throw Invalid("Service lines have no inventory catalog.");
                await events.AddAsync(new ProcurementRequestEvent { RequestId = request.Id, Action = "CATALOG_RESOLVED", Outcome = "Resolved",
                    Payload = ProcurementJson.Write(new RequestCatalogBinding { SourceLineCode = line.SourceLineCode, CategoryCode = categoryCode, MaterialCode = materialCode }),
                    ActorAccountId = actor.Id, OccurredAt = clock.GetUtcNow() }, token);
            }
            request.Version++;
            await CommandEventAsync(request, input.RequestId, actor.Id, hash, "CATALOGS_RESOLVED", "Resolved", input.Lines, token);
            await workflow.RefreshPurchaseAsync(request.Id, actor.Id, token);
            return request.Version;
        }, ct);
}
