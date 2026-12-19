#nullable enable
using System.Collections.Generic;

namespace Kean.Application.Query.ViewModels;

public sealed record AlarmTrendBucket(string Key, long Count);
public sealed record AlarmDeviceCount(string Device, long Count);
public sealed record AlarmPointCount(string Point, long Count);
public sealed record AlarmCodeCount(string Code, long Count);

// 只统计持久化的报警记录；同一设备的不同记录不等价于不同的物理故障。
public sealed record AlarmAnalysisView(
    string Source, string Period, string SiteId, string SiteOffset, string SiteToday, int SiteHour,
    string From, string Until, long Total, bool Complete, IReadOnlyList<AlarmTrendBucket> Buckets,
    IReadOnlyList<AlarmDeviceCount> Devices, long UnknownDevice, IReadOnlyList<AlarmPointCount> Points,
    long UnknownPoint, string? Device, IReadOnlyList<AlarmCodeCount> Codes, long UnknownCode, IReadOnlyList<long> Hours);
