namespace ArcProbe.Application.Requests;

public sealed record UiTraceRequest(
    string ProfilePath,
    string TextureName,
    int? CellX = null,
    int? CellY = null,
    string? CompareIndependentPath = null);
