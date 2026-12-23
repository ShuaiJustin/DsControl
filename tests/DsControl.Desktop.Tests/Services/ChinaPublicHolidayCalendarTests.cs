using DsControl.Desktop.Services;
using FluentAssertions;

namespace DsControl.Desktop.Tests.Services;

public sealed class ChinaPublicHolidayCalendarTests
{
    [Fact]
    public void Get_returns_official_2026_holidays_and_makeup_workdays()
    {
        var entries = ChinaPublicHolidayCalendar.Get(2026);

        entries.Should().BeEquivalentTo(
            new[]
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
            },
            options => options.WithStrictOrdering());
        entries.Count(entry => !entry.IsMakeupWorkday).Should().Be(7);
        entries.Count(entry => entry.IsMakeupWorkday).Should().Be(6);
    }

    [Fact]
    public void Calendar_exposes_supported_year_and_official_source()
    {
        ChinaPublicHolidayCalendar.SupportedYears.Should().Equal(2026);
        ChinaPublicHolidayCalendar.Get(2025).Should().BeEmpty();
        ChinaPublicHolidayCalendar.SourceDocumentNumber.Should().Be("国办发明电〔2025〕7号");
        ChinaPublicHolidayCalendar.SourceUrl.Should().Be(
            "https://www.gov.cn/zhengce/zhengceku/202511/content_7047091.htm");
    }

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
