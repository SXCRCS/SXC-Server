#nullable enable
using System.Collections.Generic;

namespace Kean.Application.Query.ViewModels;

public sealed record AlarmBatch(string Source, bool Truncated, IReadOnlyList<AlarmItem> Items);
public sealed record AlarmItem(object Id, string? Device, object? Code, string? At, string? ClearedAt,
    string? Type = null, string? SiteId = null, string? Level = null, string? Kind = null, string? Message = null,
    int? Layer = null, int? CellIdx = null, string? RouteId = null,
    string? CellCode = null, string? Axis = null, string? TaskNo = null, string? Barcode = null, string? Location = null, string? TaskInfo = null);
