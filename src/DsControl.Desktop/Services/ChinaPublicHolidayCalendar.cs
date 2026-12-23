namespace DsControl.Desktop.Services;

public sealed record ChinaPublicHolidayCalendarEntry(
    string Name,
    DateOnly BeginDate,
    DateOnly EndDate,
    bool IsMakeupWorkday);

public static class ChinaPublicHolidayCalendar
{
    public const string SourceDocumentNumber = "国办发明电〔2025〕7号";
    public const string SourceUrl =
        "https://www.gov.cn/zhengce/zhengceku/202511/content_7047091.htm";

    private static readonly IReadOnlyList<ChinaPublicHolidayCalendarEntry> Entries2026 =
        Array.AsReadOnly(new[]
        {
            Entry("元旦", 1, 1, 1, 3),
            Entry("元旦调休工作日", 1, 4, 1, 4, true),
            Entry("春节调休工作日", 2, 14, 2, 14, true),
            Entry("春节", 2, 15, 2, 23),
            Entry("春节调休工作日", 2, 28, 2, 28, true),
            Entry("清明节", 4, 4, 4, 6),
            Entry("劳动节", 5, 1, 5, 5),
            Entry("劳动节调休工作日", 5, 9, 5, 9, true),
            Entry("端午节", 6, 19, 6, 21),
            Entry("国庆节调休工作日", 9, 20, 9, 20, true),
            Entry("中秋节", 9, 25, 9, 27),
            Entry("国庆节", 10, 1, 10, 7),
            Entry("国庆节调休工作日", 10, 10, 10, 10, true)
        });

    public static IReadOnlyList<int> SupportedYears { get; } =
        Array.AsReadOnly(new[] { 2026 });

    public static IReadOnlyList<ChinaPublicHolidayCalendarEntry> Get(int year) =>
        year == 2026 ? Entries2026 : Array.Empty<ChinaPublicHolidayCalendarEntry>();

    private static ChinaPublicHolidayCalendarEntry Entry(
        string name,
        int beginMonth,
        int beginDay,
        int endMonth,
        int endDay,
        bool isMakeupWorkday = false) =>
        new(
            name,
            new DateOnly(2026, beginMonth, beginDay),
            new DateOnly(2026, endMonth, endDay),
            isMakeupWorkday);
}
