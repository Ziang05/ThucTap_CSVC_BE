namespace CSVC.UseCases.History.DTOs;

public sealed class ActivityHistoryDto : HistoryListItemDto
{
    public string? DisplayCode { get; init; }
    public string? Name { get; init; }
    public Guid? RequestId { get; init; }
    public string? BeforeData { get; init; }
    public string? AfterData { get; init; }
    public string? ChangedFields { get; init; }
    public string? BusinessOutcome { get; init; }
}
