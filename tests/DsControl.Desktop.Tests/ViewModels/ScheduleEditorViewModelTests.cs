using DsControl.Contracts;
using DsControl.Desktop.Tests.Support;
using DsControl.Desktop.ViewModels;
using FluentAssertions;

namespace DsControl.Desktop.Tests.ViewModels;

public sealed class ScheduleEditorViewModelTests
{
    [Fact]
    public void Holiday_import_explains_coverage_source_and_manual_entry()
    {
        var vm = CreateFixture(ValidSchedule()).ViewModel;
        vm.HolidayCalendarCoverageText.Should().Contain("2026").And.Contain("添加特殊日期");
        vm.HolidayCalendarSourceText.Should().Contain("国办发明电〔2025〕7号");
        vm.HolidayCalendarSourceUrl.Should().StartWith("https://www.gov.cn/");
        var count = vm.Holidays.Count;
        vm.AddHolidayCommand.Execute(null);
        vm.Holidays.Count.Should().Be(count + 1);
    }

    [Theory]
    [InlineData("Name")]
    [InlineData("Enabled")]
    [InlineData("Mode")]
    [InlineData("Weekly")]
    [InlineData("Holiday")]
    public async Task Unsaved_changes_cannot_sync_an_older_saved_plan(string change)
    {
        var schedule = ValidSchedule() with { Revision = 1, SyncState = "Synced" };
        var fixture = CreateFixture(schedule);
        var vm = fixture.ViewModel;
        switch (change)
        {
            case "Name": vm.Name = "Edited"; break;
            case "Enabled": vm.Enabled = false; break;
            case "Mode": vm.ExecutionMode = "Local"; break;
            case "Weekly": vm.WeeklyRules[0].Segments[0].State = "Normal"; break;
            case "Holiday": vm.AddHolidayCommand.Execute(null); break;
        }

        vm.SyncCommand.CanExecute(null).Should().BeFalse();
        await vm.SyncCommand.ExecuteAsync(null);

        fixture.Rpc.SyncScheduleRequests.Should().BeEmpty();
        vm.SyncStateText.Should().NotBe("已同步");
        vm.ResultText.Should().NotBe("计划已生效");
    }

    [Fact]
    public async Task Saving_edited_holiday_allows_sync_of_the_new_saved_rule()
    {
        var schedule = ValidSchedule() with
        {
            Revision = 1,
            Holidays = [new HolidayExceptionDto("2026-10-01", "2026-10-07",
                [new ScheduleSegmentDto("00:00:00", "24:00:00", "RemainClosed")], "Holiday")]
        };
        var fixture = CreateFixture(schedule);
        fixture.ViewModel.Holidays[0].Behavior = "NormalAllDay";
        var saved = schedule with { Revision = 2, Holidays = [fixture.ViewModel.Holidays[0].ToDto()] };
        fixture.Rpc.SaveScheduleResponse = saved;
        fixture.Rpc.SyncScheduleResponse = saved with { SyncState = "Synced" };

        await fixture.ViewModel.SaveCommand.ExecuteAsync(null);
        fixture.ViewModel.SyncCommand.CanExecute(null).Should().BeTrue();
        await fixture.ViewModel.SyncCommand.ExecuteAsync(null);

        fixture.Rpc.SyncScheduleRequests.Should().ContainSingle();
        fixture.ViewModel.Holidays[0].Segments[0].State.Should().Be("Normal");
        fixture.ViewModel.ResultText.Should().Be("计划已生效");
    }

    [Fact]
    public void Overlap_disables_save_and_displays_exact_error()
    {
        var fixture = CreateFixture(OverlappingSchedule());

        fixture.ViewModel.SaveCommand.CanExecute(null).Should().BeFalse();
        fixture.ViewModel.ValidationMessages.Should().Contain("星期一的时间段不能重叠");
    }

    [Fact]
    public async Task Device_mode_save_does_not_imply_sync()
    {
        var fixture = CreateFixture(ValidSchedule());

        await fixture.ViewModel.SaveCommand.ExecuteAsync(null);

        fixture.Rpc.SaveScheduleRequests.Should().ContainSingle();
        fixture.Rpc.SyncScheduleRequests.Should().BeEmpty();
        fixture.ViewModel.SyncState.Should().Be("Draft");
    }

    [Fact]
    public async Task Occupied_device_plan_requires_a_second_adoption_confirmation()
    {
        var schedule = ValidSchedule() with { Revision = 1 };
        var confirmations = new RecordingConfirmationService(true);
        var rpc = new RecordingRpc();
        rpc.EnqueueSyncSchedule(schedule with { SyncState = "PendingAdoption" });
        rpc.EnqueueSyncSchedule(schedule with { SyncState = "Synced" });
        var session = new SessionContext();
        session.Set("test-session-token", DateTimeOffset.UtcNow.AddMinutes(30));
        var vm = new ScheduleEditorViewModel(rpc, session, confirmations, schedule);

        await vm.SyncCommand.ExecuteAsync(null);

        rpc.SyncScheduleRequests.Select(request => request.AdoptionConfirmed)
            .Should().Equal(false, true);
        confirmations.ScheduleSyncRequests.Select(request => request.AdoptionRequired)
            .Should().Equal(false, true);
        vm.SyncState.Should().Be("Synced");
    }

    [Fact]
    public void Device_plan_error_uses_chinese_summary_and_preserves_technical_details()
    {
        const string safeError =
            "DEVICE_PLAN_WRITE_REJECTED; resource=WeekPlan; status=400";
        var fixture = CreateFixture(ValidSchedule() with
        {
            SyncState = "OutOfSync",
            LastError = safeError
        });

        fixture.ViewModel.LastErrorText.Should().Be("设备拒绝计划数据");
        fixture.ViewModel.LastErrorToolTipText.Should().Contain(safeError);
    }

    [Fact]
    public void Holiday_editor_can_add_and_remove_segments()
    {
        var fixture = CreateFixture(ValidSchedule());

        fixture.ViewModel.AddHolidayCommand.Execute(null);
        var holiday = fixture.ViewModel.Holidays.Should().ContainSingle().Subject;
        holiday.AddSegmentCommand.Execute(null);

        holiday.IsCustom.Should().BeTrue();
        holiday.Segments.Should().ContainSingle();

        holiday.AddSegmentCommand.Execute(null);
        holiday.RemoveSegmentCommand.Execute(holiday.Segments.Last());

        holiday.Segments.Should().ContainSingle();
        fixture.ViewModel.SaveCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void China_calendar_import_adds_holidays_and_copies_first_workday_rule()
    {
        var fixture = CreateFixture(ValidSchedule());

        fixture.ViewModel.ImportChinaHolidaysCommand.Execute(null);

        fixture.ViewModel.Holidays.Should().HaveCount(13);
        var springFestival = fixture.ViewModel.Holidays.Single(item => item.Name == "春节");
        springFestival.BeginDate.Should().Be(new DateTime(2026, 2, 15));
        springFestival.EndDate.Should().Be(new DateTime(2026, 2, 23));
        springFestival.Behavior.Should().Be("NormalAllDay");
        fixture.ViewModel.Holidays.Where(item => !item.Name.Contains("调休工作日", StringComparison.Ordinal))
            .Should().HaveCount(7).And.OnlyContain(item =>
                item.Segments.Count == 1
                && item.Segments[0].BeginTime == "00:00:00"
                && item.Segments[0].EndTime == "24:00:00"
                && item.Segments[0].State == "Normal");
        var makeup = fixture.ViewModel.Holidays.Single(item =>
            item.Name.StartsWith("元旦调休工作日", StringComparison.Ordinal));
        makeup.Name.Should().Contain("星期一");
        makeup.Behavior.Should().Be("Custom");
        makeup.Segments.Should().ContainSingle();
        makeup.Segments[0].BeginTime.Should().Be("08:30:00");
        makeup.Segments[0].EndTime.Should().Be("18:00:00");
        makeup.Segments[0].State.Should().Be("RemainOpen");
        fixture.ViewModel.HolidayImportMessage.Should().Contain("新增 13 条");
    }

    [Fact]
    public void China_calendar_import_is_idempotent_and_does_not_replace_overlap()
    {
        var existing = new HolidayExceptionDto(
            "2026-01-01",
            "2026-01-03",
            [new ScheduleSegmentDto("10:00:00", "12:00:00", "Normal")],
            "已有元旦安排");
        var fixture = CreateFixture(ValidSchedule() with { Holidays = [existing] });

        fixture.ViewModel.ImportChinaHolidaysCommand.Execute(null);
        fixture.ViewModel.ImportChinaHolidaysCommand.Execute(null);

        fixture.ViewModel.Holidays.Should().HaveCount(13);
        var preserved = fixture.ViewModel.Holidays.Single(item => item.Name == "已有元旦安排");
        preserved.Segments.Should().ContainSingle();
        preserved.Segments[0].BeginTime.Should().Be("10:00:00");
        fixture.ViewModel.HolidayImportMessage.Should().Contain("新增 0 条");
        fixture.ViewModel.HolidayImportMessage.Should().Contain("跳过 13 条");
    }

    [Fact]
    public void China_calendar_import_requires_a_configured_workday_rule()
    {
        var fixture = CreateFixture(ValidSchedule() with { WeeklyRules = [] });

        fixture.ViewModel.ImportChinaHolidaysCommand.CanExecute(null).Should().BeFalse();
        fixture.ViewModel.HolidayImportMessage.Should().Contain("工作日");

        fixture.ViewModel.WeeklyRules.Single(rule => rule.Day == "Monday")
            .AddSegmentCommand.Execute(null);

        fixture.ViewModel.ImportChinaHolidaysCommand.CanExecute(null).Should().BeTrue();
        fixture.ViewModel.HolidayImportMessage.Should().BeEmpty();

        fixture.ViewModel.WeeklyRules.Single(rule => rule.Day == "Monday")
            .RemoveSegmentCommand.Execute(
                fixture.ViewModel.WeeklyRules.Single(rule => rule.Day == "Monday").Segments.Single());
        fixture.ViewModel.ImportChinaHolidaysCommand.Execute(null);

        fixture.ViewModel.Holidays.Should().BeEmpty();
        fixture.ViewModel.HolidayImportMessage.Should().Contain("工作日");
    }

    [Fact]
    public void China_calendar_import_skips_invalid_monday_and_uses_valid_tuesday()
    {
        var schedule = ValidSchedule() with
        {
            WeeklyRules =
            [
                new WeeklyRuleDto(
                    "Monday",
                    [new ScheduleSegmentDto("18:00:00", "08:30:00", "RemainOpen")]),
                new WeeklyRuleDto(
                    "Tuesday",
                    [new ScheduleSegmentDto("09:00:00", "17:00:00", "Normal")])
            ]
        };
        var fixture = CreateFixture(schedule);

        fixture.ViewModel.ImportChinaHolidaysCommand.Execute(null);

        var makeup = fixture.ViewModel.Holidays.Single(item =>
            item.Name.StartsWith("元旦调休工作日", StringComparison.Ordinal));
        makeup.Name.Should().Contain("星期二");
        makeup.Segments.Should().ContainSingle();
        makeup.Segments[0].BeginTime.Should().Be("09:00:00");
        makeup.Segments[0].State.Should().Be("Normal");
    }

    [Fact]
    public void China_calendar_import_rejects_when_only_workday_rule_is_invalid()
    {
        var schedule = ValidSchedule() with
        {
            WeeklyRules =
            [
                new WeeklyRuleDto(
                    "Monday",
                    [new ScheduleSegmentDto("invalid", "18:00:00", "RemainOpen")])
            ]
        };
        var fixture = CreateFixture(schedule);

        fixture.ViewModel.ImportChinaHolidaysCommand.Execute(null);

        fixture.ViewModel.Holidays.Should().BeEmpty();
        fixture.ViewModel.HolidayImportMessage.Should().Contain("工作日");
    }

    [Fact]
    public void Holiday_behavior_switches_between_all_day_and_custom_segments()
    {
        var fixture = CreateFixture(ValidSchedule());
        fixture.ViewModel.AddHolidayCommand.Execute(null);
        var holiday = fixture.ViewModel.Holidays.Should().ContainSingle().Subject;

        holiday.Behavior = "OpenAllDay";

        holiday.IsCustom.Should().BeFalse();
        holiday.Segments.Should().ContainSingle();
        holiday.Segments[0].BeginTime.Should().Be("00:00:00");
        holiday.Segments[0].EndTime.Should().Be("24:00:00");
        holiday.Segments[0].State.Should().Be("RemainOpen");

        holiday.Behavior = "NormalAllDay";

        holiday.IsCustom.Should().BeFalse();
        holiday.Segments.Should().ContainSingle().Which.State.Should().Be("Normal");
        holiday.ToDto().Segments.Should().ContainSingle().Which.EndTime.Should().Be("24:00:00");

        holiday.Behavior = "Custom";

        holiday.IsCustom.Should().BeTrue();
        holiday.Segments.Should().ContainSingle();
        holiday.Segments[0].BeginTime.Should().Be("09:00:00");
        holiday.Segments[0].EndTime.Should().Be("18:00:00");
    }

    [Fact]
    public void Removing_invalid_holiday_revalidates_and_clears_error()
    {
        var fixture = CreateFixture(ValidSchedule());
        fixture.ViewModel.AddHolidayCommand.Execute(null);
        var holiday = fixture.ViewModel.Holidays.Should().ContainSingle().Subject;
        holiday.BeginDate = new DateTime(2026, 7, 10);
        holiday.EndDate = new DateTime(2026, 7, 1);
        fixture.ViewModel.ValidationMessages.Should().NotBeEmpty();
        fixture.ViewModel.SaveCommand.CanExecute(null).Should().BeFalse();

        fixture.ViewModel.RemoveHolidayCommand.Execute(holiday);

        fixture.ViewModel.ValidationMessages.Should().BeEmpty();
        fixture.ViewModel.SaveCommand.CanExecute(null).Should().BeTrue();
    }

    [Fact]
    public void Execution_mode_selection_exposes_chinese_labels_and_switches_atomically()
    {
        var fixture = CreateFixture(ValidSchedule());

        fixture.ViewModel.StateOptions.Select(option => option.Label)
            .Should().Equal("常开", "锁闭（禁止通行）", "常闭（刷脸通行）");
        fixture.ViewModel.IsDeviceMode.Should().BeTrue();

        fixture.ViewModel.IsLocalMode = true;

        fixture.ViewModel.ExecutionMode.Should().Be("Local");
        fixture.ViewModel.IsLocalMode.Should().BeTrue();
        fixture.ViewModel.IsDeviceMode.Should().BeFalse();
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("Local")]
    public async Task New_special_date_defaults_to_normal_access_when_saved(string mode)
    {
        var fixture = CreateFixture(ValidSchedule() with { ExecutionMode = mode });
        fixture.ViewModel.AddHolidayCommand.Execute(null);
        var holiday = fixture.ViewModel.Holidays.Single();

        holiday.Behavior.Should().Be("NormalAllDay");
        await fixture.ViewModel.SaveCommand.ExecuteAsync(null);

        fixture.Rpc.SaveScheduleRequests.Should().ContainSingle().Which.Schedule
            .Holidays.Single().Segments.Should().ContainSingle().Which
            .Should().Be(new ScheduleSegmentDto("00:00:00", "24:00:00", "Normal"));
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("Local")]
    public async Task Imported_public_holidays_save_as_normal_without_syncing_automatically(string mode)
    {
        var fixture = CreateFixture(ValidSchedule() with { ExecutionMode = mode });
        fixture.ViewModel.ImportChinaHolidaysCommand.Execute(null);

        await fixture.ViewModel.SaveCommand.ExecuteAsync(null);

        var saved = fixture.Rpc.SaveScheduleRequests.Should().ContainSingle().Which.Schedule;
        saved.Holidays.Where(item => !item.Name!.Contains("调休工作日", StringComparison.Ordinal))
            .Should().HaveCount(7).And.OnlyContain(item =>
                item.Segments.Count == 1 && item.Segments[0].State == "Normal");
        fixture.Rpc.SyncScheduleRequests.Should().BeEmpty();
    }

    [Fact]
    public void New_custom_holiday_segments_default_to_normal_but_explicit_prohibition_is_preserved()
    {
        var fixture = CreateFixture(ValidSchedule());
        fixture.ViewModel.AddHolidayCommand.Execute(null);
        var holiday = fixture.ViewModel.Holidays.Single();
        holiday.Behavior = "Custom";
        holiday.Segments.Should().ContainSingle().Which.State.Should().Be("Normal");

        holiday.AddSegmentCommand.Execute(null);

        holiday.Segments.Should().HaveCount(2).And.OnlyContain(item => item.State == "Normal");
        holiday.Behavior = "ClosedAllDay";
        holiday.Segments.Should().ContainSingle().Which.State.Should().Be("RemainClosed");
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("Local")]
    public async Task Selecting_normally_closed_saves_normal_for_weekly_and_special_date_rules(string mode)
    {
        var fixture = CreateFixture(ValidSchedule() with { ExecutionMode = mode });
        var vm = fixture.ViewModel;
        var normallyClosed = vm.StateOptions.Single(option => option.Label == "常闭（刷脸通行）");
        vm.WeeklyRules.Single(rule => rule.Day == "Monday").Segments[0].State = normallyClosed.Value;
        vm.AddHolidayCommand.Execute(null);
        var holiday = vm.Holidays.Single();
        holiday.Behavior = holiday.BehaviorOptions.Single(option => option.Label == "全天常闭").Value;

        await vm.SaveCommand.ExecuteAsync(null);

        var saved = fixture.Rpc.SaveScheduleRequests.Should().ContainSingle().Which.Schedule;
        saved.WeeklyRules.Single().Segments.Single().State.Should().Be("Normal");
        saved.Holidays.Single().Segments.Single().State.Should().Be("Normal");
    }

    [Theory]
    [InlineData("Device")]
    [InlineData("Local")]
    public async Task Existing_force_closed_rules_remain_prohibited_and_are_not_migrated(string mode)
    {
        var schedule = ValidSchedule() with
        {
            ExecutionMode = mode,
            WeeklyRules = [new WeeklyRuleDto("Monday",
                [new ScheduleSegmentDto("08:30:00", "18:00:00", "RemainClosed")])],
            Holidays = [new HolidayExceptionDto("2026-10-01", "2026-10-01",
                [new ScheduleSegmentDto("00:00:00", "24:00:00", "RemainClosed")], "禁行安排")],
        };
        var fixture = CreateFixture(schedule);
        var vm = fixture.ViewModel;
        vm.StateOptions.Single(option => option.Value == "RemainClosed").Label.Should().Be("锁闭（禁止通行）");
        var holiday = vm.Holidays.Single();
        holiday.BehaviorOptions.Single(option => option.Value == holiday.Behavior).Label
            .Should().Be("全天锁闭（禁行）");

        await vm.SaveCommand.ExecuteAsync(null);

        var saved = fixture.Rpc.SaveScheduleRequests.Should().ContainSingle().Which.Schedule;
        saved.WeeklyRules.Should().BeEquivalentTo(schedule.WeeklyRules);
        saved.Holidays.Should().BeEquivalentTo(schedule.Holidays);
    }

    [Fact]
    public void Editing_saved_schedule_does_not_show_premature_error_before_sync()
    {
        var fixture = CreateFixture(ValidSchedule() with { Revision = 1 });
        var vm = fixture.ViewModel;

        vm.Name = "工作日开放-调整";

        vm.HasUnsavedChanges.Should().BeTrue();
        vm.SyncStateText.Should().Be("未保存");
        vm.ResultIsError.Should().BeFalse();
        vm.ResultText.Should().BeEmpty();
    }

    private static EditorFixture CreateFixture(ScheduleDto schedule)
    {
        var rpc = new RecordingRpc { SaveScheduleResponse = schedule with { Revision = 1 } };
        var session = new SessionContext();
        session.Set("test-session-token", DateTimeOffset.UtcNow.AddMinutes(30));
        return new EditorFixture(
            rpc,
            new ScheduleEditorViewModel(
                rpc,
                session,
                new RecordingConfirmationService(true),
                schedule));
    }

    private static ScheduleDto ValidSchedule() => new(
        Guid.Parse("10000000-0000-0000-0000-000000000001"),
        Guid.Parse("20000000-0000-0000-0000-000000000001"),
        1,
        "工作日开放",
        "Device",
        "China Standard Time",
        true,
        [
            new WeeklyRuleDto(
                "Monday",
                [
                    new ScheduleSegmentDto("08:30:00", "18:00:00", "RemainOpen")
                ])
        ],
        [],
        "Draft",
        null,
        0);

    private static ScheduleDto OverlappingSchedule() => ValidSchedule() with
    {
        WeeklyRules =
        [
            new WeeklyRuleDto(
                "Monday",
                [
                    new ScheduleSegmentDto("08:30:00", "12:00:00", "RemainOpen"),
                    new ScheduleSegmentDto("11:00:00", "18:00:00", "RemainClosed")
                ])
        ]
    };

    private sealed record EditorFixture(
        RecordingRpc Rpc,
        ScheduleEditorViewModel ViewModel);
}
