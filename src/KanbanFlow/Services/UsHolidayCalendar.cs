using System.Collections.Concurrent;

namespace KanbanFlow.Services;

/// <summary>
/// Observed US Federal Holiday date computed under 5 U.S.C. 6103(a) rules.
/// </summary>
public sealed record UsHoliday(
    DateOnly Date,
    string Name,
    DateOnly ActualDate,
    bool IsObserved);

/// <summary>
/// Pure, DB-free US Federal Holiday calendar computing all 11 federal holidays per year
/// (including Saturday -> Friday and Sunday -> Monday observed shifts).
/// </summary>
public static class UsHolidayCalendar
{
    private static readonly ConcurrentDictionary<int, IReadOnlyDictionary<DateOnly, UsHoliday>> ByYearCache = new();

    public static bool TryGetHoliday(DateOnly date, out UsHoliday? holiday)
    {
        var map = GetYearMap(date.Year);
        return map.TryGetValue(date, out holiday);
    }

    public static IReadOnlyList<UsHoliday> GetHolidaysForYear(int year) =>
        GetYearMap(year).Values.OrderBy(h => h.Date).ToList();

    public static IReadOnlyList<UsHoliday> GetHolidaysInRange(DateOnly start, DateOnly end)
    {
        if (end < start)
            return [];

        var list = new List<UsHoliday>();
        for (var yr = start.Year; yr <= end.Year; yr++)
        {
            foreach (var h in GetHolidaysForYear(yr))
            {
                if (h.Date >= start && h.Date <= end)
                    list.Add(h);
            }
        }
        return list;
    }

    private static IReadOnlyDictionary<DateOnly, UsHoliday> GetYearMap(int year) =>
        ByYearCache.GetOrAdd(year, BuildYearMap);

    private static IReadOnlyDictionary<DateOnly, UsHoliday> BuildYearMap(int year)
    {
        var map = new Dictionary<DateOnly, UsHoliday>();

        static DateOnly ObserveFixed(DateOnly actual) => actual.DayOfWeek switch
        {
            DayOfWeek.Saturday => actual.AddDays(-1),
            DayOfWeek.Sunday => actual.AddDays(1),
            _ => actual
        };

        void AddObservedFixed(string name, DateOnly actual)
        {
            var observed = ObserveFixed(actual);
            if (observed.Year == year)
            {
                map[observed] = new UsHoliday(observed, name, actual, observed != actual);
            }
        }

        // Fixed-date holidays with OPM Sat -> Fri / Sun -> Mon observed rules
        AddObservedFixed("New Year's Day", new DateOnly(year, 1, 1));
        AddObservedFixed("New Year's Day (Observed)", new DateOnly(year + 1, 1, 1)); // Dec 31 when next Jan 1 falls on Saturday
        AddObservedFixed("Juneteenth", new DateOnly(year, 6, 19));
        AddObservedFixed("Independence Day", new DateOnly(year, 7, 4));
        AddObservedFixed("Veterans Day", new DateOnly(year, 11, 11));
        AddObservedFixed("Christmas Day", new DateOnly(year, 12, 25));

        // Floating weekday federal holidays
        AddFloating(map, "Martin Luther King Jr. Day", NthWeekdayOfMonth(year, 1, DayOfWeek.Monday, 3));
        AddFloating(map, "Presidents' Day", NthWeekdayOfMonth(year, 2, DayOfWeek.Monday, 3));
        AddFloating(map, "Memorial Day", LastWeekdayOfMonth(year, 5, DayOfWeek.Monday));
        AddFloating(map, "Labor Day", NthWeekdayOfMonth(year, 9, DayOfWeek.Monday, 1));
        AddFloating(map, "Columbus Day / Indigenous Peoples' Day", NthWeekdayOfMonth(year, 10, DayOfWeek.Monday, 2));
        AddFloating(map, "Thanksgiving Day", NthWeekdayOfMonth(year, 11, DayOfWeek.Thursday, 4));

        return map;
    }

    private static void AddFloating(Dictionary<DateOnly, UsHoliday> map, string name, DateOnly date) =>
        map[date] = new UsHoliday(date, name, date, IsObserved: false);

    private static DateOnly NthWeekdayOfMonth(int year, int month, DayOfWeek dayOfWeek, int n)
    {
        var first = new DateOnly(year, month, 1);
        var offset = ((int)dayOfWeek - (int)first.DayOfWeek + 7) % 7;
        return first.AddDays(offset + (n - 1) * 7);
    }

    private static DateOnly LastWeekdayOfMonth(int year, int month, DayOfWeek dayOfWeek)
    {
        var last = new DateOnly(year, month, DateTime.DaysInMonth(year, month));
        var offset = ((int)last.DayOfWeek - (int)dayOfWeek + 7) % 7;
        return last.AddDays(-offset);
    }
}
