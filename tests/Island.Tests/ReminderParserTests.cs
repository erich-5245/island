using Island.Modules.Reminder;

namespace Island.Tests;

public class ReminderParserTests
{
    // 2026-12-08(週二)14:10:05
    private static readonly DateTime Now = new(2026, 12, 8, 14, 10, 5);

    private static void Check(string input, DateTime due, string title)
    {
        var r = ReminderParser.Parse(input, Now);
        Assert.NotNull(r);
        Assert.Equal(due, r!.Due);
        Assert.Equal(title, r.Title);
    }

    [Fact] public void Minutes_later() => Check("20 分鐘後 拿衣服", Now.AddMinutes(20), "拿衣服");
    [Fact] public void Minutes_without_space() => Check("20分鐘後拿衣服", Now.AddMinutes(20), "拿衣服");
    [Fact] public void Title_first() => Check("拿衣服 10分後", Now.AddMinutes(10), "拿衣服");
    [Fact] public void Chinese_numbers() => Check("二十分鐘後 關火", Now.AddMinutes(20), "關火");
    [Fact] public void Half_an_hour() => Check("半小時後 出門", Now.AddMinutes(30), "出門");
    [Fact] public void Hour_and_a_half() => Check("1小時半後 開會", Now.AddMinutes(90), "開會");
    [Fact] public void Hours_and_minutes() => Check("2 小時 15 分鐘後 吃藥", Now.AddMinutes(135), "吃藥");
    [Fact] public void Two_hours_in_chinese() => Check("兩個小時後 休息", Now.AddHours(2), "休息");
    [Fact] public void Seconds() => Check("90秒後 泡麵", Now.AddSeconds(90), "泡麵");
    [Fact] public void English_units() => Check("15 min tea", Now.AddMinutes(15), "tea");
    [Fact] public void Full_width_digits() => Check("５分鐘後　喝水", Now.AddMinutes(5), "喝水");
    [Fact] public void Filler_words_are_dropped() => Check("提醒我 5 分鐘後 喝水", Now.AddMinutes(5), "喝水");
    [Fact] public void No_title() => Check("10分鐘後", Now.AddMinutes(10), "提醒");

    [Fact] public void Clock_time_today() => Check("15:30 開會", Now.Date.AddHours(15).AddMinutes(30), "開會");
    [Fact] public void Afternoon_half_past() => Check("下午3點半 開會", Now.Date.AddHours(15).AddMinutes(30), "開會");
    [Fact] public void Evening_chinese() => Check("晚上八點 倒垃圾", Now.Date.AddHours(20), "倒垃圾");
    [Fact] public void Hour_and_minutes_chinese() => Check("下午4點15分 打電話", Now.Date.AddHours(16).AddMinutes(15), "打電話");
    [Fact] public void Tomorrow() => Check("明天 9:00 繳費", Now.Date.AddDays(1).AddHours(9), "繳費");
    [Fact] public void Day_after_tomorrow_morning() => Check("後天早上7點 晨跑", Now.Date.AddDays(2).AddHours(7), "晨跑");
    [Fact] public void Noon() => Check("中午12點 吃飯", Now.Date.AddDays(1).AddHours(12), "吃飯");
    [Fact] public void Past_time_without_day_is_tomorrow() => Check("9:00 晨會", Now.Date.AddDays(1).AddHours(9), "晨會");
    [Fact] public void Bare_hour_means_this_afternoon() => Check("3點 開會", Now.Date.AddHours(15), "開會");
    [Fact] public void Tonight() => Check("今晚9點 洗衣服", Now.Date.AddHours(21), "洗衣服");

    [Theory]
    [InlineData("")]
    [InlineData("拿衣服")]
    [InlineData("今天 8:00 早餐")]      // 已經過了,而且寫了「今天」
    [InlineData("25:00 不存在")]
    [InlineData("0 分鐘後")]
    public void Rejects(string input) => Assert.Null(ReminderParser.Parse(input, Now));

    [Theory]
    [InlineData("十", 10)]
    [InlineData("十五", 15)]
    [InlineData("二十", 20)]
    [InlineData("三十五", 35)]
    [InlineData("兩", 2)]
    [InlineData("45", 45)]
    [InlineData("十十", null)]
    public void Chinese_number_conversion(string text, int? value) => Assert.Equal(value, ReminderParser.Number(text));

    [Fact]
    public void Format_when()
    {
        Assert.Equal("15:30", ReminderFormat.When(Now.Date.AddHours(15.5), Now));
        Assert.Equal("明天 09:00", ReminderFormat.When(Now.Date.AddDays(1).AddHours(9), Now));
        Assert.Equal("後天 07:00", ReminderFormat.When(Now.Date.AddDays(2).AddHours(7), Now));
        Assert.Equal("12/11 07:00", ReminderFormat.When(Now.Date.AddDays(3).AddHours(7), Now));
    }

    [Fact]
    public void Format_left()
    {
        Assert.Equal("30 秒", ReminderFormat.Left(Now.AddSeconds(30), Now));
        Assert.Equal("20 分鐘", ReminderFormat.Left(Now.AddMinutes(20), Now));
        Assert.Equal("2 小時", ReminderFormat.Left(Now.AddHours(2), Now));
        Assert.Equal("1 小時 30 分", ReminderFormat.Left(Now.AddMinutes(90), Now));
        Assert.Equal("現在", ReminderFormat.Left(Now.AddSeconds(-5), Now));
    }
}
