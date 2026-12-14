namespace Kean.Application.Query.ViewModels;

public sealed record DailyTaskView(string Date, string SiteToday, string SiteOffset,
    bool ManualSimulation, DailyTaskCounts Counts);

public sealed class DailyTaskCounts
{
    public long Inbound { get; set; }
    public long Outbound { get; set; }
    public long Relocation { get; set; }
    public long Other { get; set; }
    public long Total => checked(Inbound + Outbound + Relocation + Other);
}
