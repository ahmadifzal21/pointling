using System.Globalization;
using System.Text.RegularExpressions;

namespace Clicky.Windows.Voice;

/// <summary>
/// Writes numbers, money, dates, times, codes, file names and symbols as English words before Kokoro reads a line. Its G2P
/// reads "$1,249.99" as "12.49", splits "37" into "thirty, seven", drops the minus of "-12°C" and the "to" of "3-5", and spells
/// "St." as "scent" (TTS benchmark, Dec 2026: 5.6 % of words wrong on hard lines, 0.8 % with the text spelled out).
/// The rules run in order, the most specific first: dates before ranges, ranges before times, money before units.
/// </summary>
internal static partial class SpokenText
{
    public static string Spell(string text)
    {
        text = text.Replace("C++", "C plus plus").Replace("C#", "C sharp").Replace("24/7", "twenty four seven");
        text = UrlSchemeRegex().Replace(text, "");
        text = EmailRegex().Replace(text, match => $"{Dotted(match.Groups[1].Value)} at {Dotted(match.Groups[2].Value)}");
        text = WindowsPathRegex().Replace(text, match =>
            $"{match.Groups[1].Value.ToUpperInvariant()} colon backslash {match.Groups[2].Value.Replace("\\", " backslash ")}".TrimEnd());
        string beforeAbbreviations = text;
        text = AbbreviationRegex().Replace(text, match => SpellAbbreviation(match, beforeAbbreviations.Length));
        text = DottedNameRegex().Replace(text, match => match.Value.Split('.').All(part => part.Length == 1)
            ? match.Value // "U.S.", "a.m.": letters, not a file name.
            : Dotted(match.Value));
        text = IsoDateRegex().Replace(text, match => DateWords(Number(match.Groups[3]), Number(match.Groups[2]), Number(match.Groups[1]), monthFirst: true) ?? match.Value);
        text = SlashedDateRegex().Replace(text, SpellSlashedDate);
        text = DigitGroupsRegex().Replace(text, SpellDigitGroups);
        text = RangeRegex().Replace(text, match => IsYear(match.Groups[1].Value) && IsYear(match.Groups[2].Value)
            ? $"{YearWords(Number(match.Groups[1]))} to {YearWords(Number(match.Groups[2]))}"
            : $"{match.Groups[1].Value} to {match.Groups[2].Value}");
        text = MonthDayRegex().Replace(text, match =>
            $"{MonthName(match.Groups[1].Value)} {Ordinal(Number(match.Groups[2]))}{(match.Groups[3].Success ? ", " + YearWords(Number(match.Groups[3])) : "")}");
        text = DayMonthRegex().Replace(text, match =>
            $"the {Ordinal(Number(match.Groups[1]))} of {MonthName(match.Groups[2].Value)}{(match.Groups[3].Success ? " " + YearWords(Number(match.Groups[3])) : "")}");
        text = YearAfterWordRegex().Replace(text, match => $"{match.Groups[1].Value} {YearWords(Number(match.Groups[2]))}");
        text = ClockTimeRegex().Replace(text, match => TimeWords(Number(match.Groups[1]), Number(match.Groups[2]), match.Groups[3].Value));
        text = HourWithMeridiemRegex().Replace(text, match => $"{Cardinal(Number(match.Groups[1]))} {Meridiem(match.Groups[2].Value)}");
        text = MoneyRegex().Replace(text, SpellMoney);
        text = CentsRegex().Replace(text, match => $"{Cardinal(Number(match.Groups[1]))} {(match.Groups[1].Value == "1" ? "cent" : "cents")}");
        text = PercentRegex().Replace(text, match => $"{NumberWords(match.Groups[1].Value)} percent");
        text = TemperatureRegex().Replace(text, match =>
            $"{(match.Groups[1].Success ? "minus " : "")}{NumberWords(match.Groups[2].Value)} {(match.Groups[2].Value == "1" ? "degree" : "degrees")}" +
            (match.Groups[3].Value switch { "C" => " Celsius", "F" => " Fahrenheit", _ => "" }));
        text = UnitRegex().Replace(text, match =>
            $"{NumberWords(match.Groups[1].Value)} {(match.Groups[1].Value == "1" ? Units[match.Groups[2].Value].One : Units[match.Groups[2].Value].Many)}");
        text = VersionRegex().Replace(text, match => "version " + DottedNumber(match.Groups[1].Value));
        text = DottedNumberRegex().Replace(text, match => DottedNumber(match.Value));
        text = OrdinalRegex().Replace(text, match => Ordinal(Number(match.Groups[1])));
        text = HashNumberRegex().Replace(text, match => "number " + (match.Groups[1].Value.Length >= 4 ? Digits(match.Groups[1].Value) : Cardinal(Number(match.Groups[1]))));
        text = CodeRegex().Replace(text, SpellCode);
        text = VulgarFractionRegex().Replace(text, match => match.Groups[1].Success
            ? $"{Cardinal(Number(match.Groups[1]))} and {VulgarFractions[match.Groups[2].Value[0]]}"
            : VulgarFractions[match.Groups[2].Value[0]]);
        text = TimesBetweenNumbersRegex().Replace(text, " by ");
        text = MenuArrowRegex().Replace(text, ", "); // "Settings > System": a step, not "more than".
        text = SymbolRegex().Replace(text, match => match.Value.Trim() switch
        {
            "±" => " plus or minus ",
            "×" => " times ",
            "≥" => " at least ",
            "≤" => " at most ",
            "<" => " less than ",
            ">" => " more than ",
            "~" or "≈" => " about ",
            "→" => " to ",
            "&" => " and ",
            _ => " plus ",
        });
        text = MinusRegex().Replace(text, "minus ");
        text = NumberRegex().Replace(text, match => NumberWords(match.Value));
        return MultipleSpacesRegex().Replace(text, " ").Trim();
    }

    private static string SpellAbbreviation(Match match, int textLength)
    {
        string atEnd = match.Index + match.Length == textLength ? "." : ""; // Keep a sentence's last stop.
        string word = match.Value switch
        {
            "e.g." => "for example",
            "i.e." => "that is",
            "etc." => "et cetera",
            "vs." => "versus",
            "approx." => "approximately",
            "Dr." => "Doctor",
            "Mr." => "Mister",
            "Mrs." => "Missus",
            "Ms." => "Miz",
            "Prof." => "Professor",
            "Sgt." => "Sergeant",
            "Capt." => "Captain",
            "Mt." => "Mount",
            "Ave." => "Avenue",
            "Rd." => "Road",
            "Blvd." => "Boulevard",
            "Ln." => "Lane",
            "fig." or "Fig." => "figure",
            "vol." or "Vol." => "volume",
            "dept." => "department",
            "est." or "Est." => "estimated",
            "max." => "maximum",
            "ref." => "reference",
            "no." or "No." => "number",
            // "St." before a name is a saint ("St. James"), after one a street ("Main St.").
            _ => match.Groups["saint"].Success ? "Saint" : "Street",
        };
        return word + atEnd;
    }

    private static string SpellSlashedDate(Match match)
    {
        int first = Number(match.Groups[1]), second = Number(match.Groups[2]);
        if (!match.Groups[3].Success && match.Groups[1].Value[0] != '0' && first < second && second <= 10)
            return FractionWords(first, second); // "3/4" is a fraction, "09/10" a date.
        int year = match.Groups[3].Success ? Number(match.Groups[3]) : 0;
        if (year is > 0 and < 100) year += 2000;
        bool monthFirst = CultureInfo.CurrentCulture.DateTimeFormat.ShortDatePattern.StartsWith('M');
        // In the PC's order first ("03/14" here, "14/03" in the UK), else the other way round when only that is a date.
        return DateWords(monthFirst ? second : first, monthFirst ? first : second, year, monthFirst)
            ?? DateWords(monthFirst ? first : second, monthFirst ? second : first, year, !monthFirst) ?? match.Value;
    }

    private static string SpellDigitGroups(Match match)
    {
        string[] groups = match.Groups[2].Value.Split([' ', '-'], StringSplitOptions.RemoveEmptyEntries);
        bool hasCountryCode = match.Groups[1].Success;
        // Read digit by digit only what is clearly a phone or reference number: 7+ digits and a leading 0, a country code or 3+ groups.
        if (groups.Sum(group => group.Length) < 7 || !(hasCountryCode || groups.Length >= 3 || groups.Any(group => group[0] == '0'))) return match.Value;
        return (hasCountryCode ? "plus " + Digits(match.Groups[1].Value) + ", " : "") + string.Join(", ", groups.Select(Digits));
    }

    private static string SpellMoney(Match match)
    {
        (string one, string many, string centOne, string centMany) = match.Groups[2].Value switch
        {
            "€" => ("euro", "euros", "cent", "cents"),
            "£" => ("pound", "pounds", "penny", "pence"),
            "¥" => ("yen", "yen", "", ""),
            "₹" => ("rupee", "rupees", "", ""),
            _ => ("dollar", "dollars", "cent", "cents"),
        };
        string minus = match.Groups[1].Success ? "minus " : "";
        string whole = match.Groups[3].Value, fraction = match.Groups[4].Value;
        if (match.Groups[5].Success)
        {
            string scale = match.Groups[5].Value switch
            {
                "k" or "K" or "thousand" => "thousand",
                "m" or "M" or "mn" or "million" => "million",
                "bn" or "B" or "billion" => "billion",
                _ => "trillion",
            };
            return $"{minus}{NumberWords(fraction.Length > 0 ? whole + "." + fraction : whole)} {scale} {many}";
        }
        if (fraction.Length != 2 || centOne.Length == 0)
        {
            string amount = fraction.Length > 0 ? whole + "." + fraction : whole;
            return $"{minus}{NumberWords(amount)} {(amount == "1" ? one : many)}";
        }
        long units = long.Parse(whole.Replace(",", ""), CultureInfo.InvariantCulture), cents = long.Parse(fraction, CultureInfo.InvariantCulture);
        string unitWords = $"{Cardinal(units)} {(units == 1 ? one : many)}", centWords = $"{Cardinal(cents)} {(cents == 1 ? centOne : centMany)}";
        return minus + (units == 0 ? centWords : cents == 0 ? unitWords : $"{unitWords} and {centWords}");
    }

    private static string SpellCode(Match match)
    {
        // "AB-4471-Z" → "A B four four seven one Z", "B12" → "B twelve", "GPT-4" → "GPT four": short capitals are spelled,
        // long digit runs read one by one.
        IEnumerable<string> parts = CodePartRegex().Matches(match.Value).Select(part => part.Value switch
        {
            [>= '0' and <= '9', ..] digits => digits.Length >= 3 || digits[0] == '0' && digits.Length > 1 ? Digits(digits) : Cardinal(long.Parse(digits, CultureInfo.InvariantCulture)),
            var letters when letters.Length <= 3 && letters.All(char.IsUpper) => string.Join(" ", letters.ToCharArray()),
            var word => word,
        });
        return string.Join(" ", parts);
    }

    /// <summary>A number as words: "1,234" → cardinal, "3.10" → "three point one zero", "048213907" or a long run → digit by digit.</summary>
    private static string NumberWords(string number)
    {
        string[] halves = number.Split('.');
        string whole = halves[0];
        string wholeWords = whole.Contains(',') ? Cardinal(long.Parse(whole.Replace(",", ""), CultureInfo.InvariantCulture))
            : whole.Length > 15 || halves.Length == 1 && (whole.Length >= 6 || whole.Length > 1 && whole[0] == '0') ? Digits(whole)
            : Cardinal(long.Parse(whole, CultureInfo.InvariantCulture));
        return halves.Length == 1 ? wholeWords : $"{wholeWords} point {Digits(halves[1])}";
    }

    private static string DottedNumber(string number)
    {
        string[] parts = number.Split('.');
        // Four parts is an IP address, read with "dot"; anything else is a version, read with "point".
        return string.Join(parts.Length == 4 ? " dot " : " point ", parts.Select(part => NumberWords(part)));
    }

    private static string Dotted(string name) =>
        name.Replace(".", " dot ").Replace("_", " underscore ").Replace("/", " slash ").Trim();

    private static readonly string[] Ones =
        ["zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten", "eleven", "twelve", "thirteen",
         "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen"];
    private static readonly string[] Tens = ["", "", "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety"];
    private static readonly (long Size, string Name)[] Scales =
        [(1_000_000_000_000, "trillion"), (1_000_000_000, "billion"), (1_000_000, "million"), (1_000, "thousand")];

    internal static string Cardinal(long number)
    {
        if (number < 20) return Ones[number];
        if (number < 100) return Tens[number / 10] + (number % 10 > 0 ? " " + Ones[number % 10] : "");
        if (number < 1000) return Ones[number / 100] + " hundred" + (number % 100 > 0 ? " " + Cardinal(number % 100) : "");
        (long size, string name) = Scales.First(scale => number >= scale.Size);
        return Cardinal(number / size) + " " + name + (number % size > 0 ? " " + Cardinal(number % size) : "");
    }

    internal static string Ordinal(long number)
    {
        string words = Cardinal(number);
        int lastSpace = words.LastIndexOf(' ');
        string last = words[(lastSpace + 1)..];
        string ordinal = last switch
        {
            "one" => "first",
            "two" => "second",
            "three" => "third",
            "five" => "fifth",
            "eight" => "eighth",
            "nine" => "ninth",
            "twelve" => "twelfth",
            _ when last.EndsWith('y') => last[..^1] + "ieth",
            _ => last + "th",
        };
        return words[..(lastSpace + 1)] + ordinal;
    }

    internal static string YearWords(int year) =>
        year % 1000 < 10 && year % 1000 > 0 || year % 1000 == 0 ? Cardinal(year) // "two thousand five", "two thousand"
        : year % 100 == 0 ? Cardinal(year / 100) + " hundred"
        : Cardinal(year / 100) + (year % 100 < 10 ? " oh " : " ") + Cardinal(year % 100);

    private static string TimeWords(int hour, int minute, string meridiem)
    {
        string suffix = meridiem.Length > 0 ? " " + Meridiem(meridiem) : "";
        if (minute == 0) return Cardinal(hour) + (suffix.Length > 0 ? suffix : hour <= 12 ? " o'clock" : " hundred");
        return Cardinal(hour) + (minute < 10 ? " oh " : " ") + Cardinal(minute) + suffix;
    }

    private static string Meridiem(string letter) => letter.ToUpperInvariant().StartsWith('A') ? "A M" : "P M";

    private static string? DateWords(int day, int month, int year, bool monthFirst)
    {
        if (month is < 1 or > 12 || day is < 1 or > 31) return null;
        string monthName = CultureInfo.InvariantCulture.DateTimeFormat.GetMonthName(month);
        string yearWords = year > 0 ? YearWords(year) : "";
        return monthFirst ? $"{monthName} {Ordinal(day)}{(year > 0 ? ", " + yearWords : "")}"
            : $"the {Ordinal(day)} of {monthName}{(year > 0 ? " " + yearWords : "")}";
    }

    private static string FractionWords(int numerator, int denominator)
    {
        string unit = denominator switch { 2 => "half", 4 => "quarter", _ => Ordinal(denominator) };
        string plural = denominator == 2 ? "halves" : unit + "s";
        return $"{Cardinal(numerator)} {(numerator == 1 ? unit : plural)}";
    }

    private static string MonthName(string written) =>
        CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.First(month => month.StartsWith(written[..3], StringComparison.OrdinalIgnoreCase));

    private static string Digits(string digits) => string.Join(" ", digits.Where(char.IsAsciiDigit).Select(digit => Ones[digit - '0']));

    private static int Number(Group group) => int.Parse(group.Value, CultureInfo.InvariantCulture);

    private static bool IsYear(string number) => number.Length == 4 && number[0] is '1' or '2' && !number.Contains('.');

    private static readonly Dictionary<string, (string One, string Many)> Units = new()
    {
        ["km/h"] = ("kilometer per hour", "kilometers per hour"), ["mph"] = ("mile per hour", "miles per hour"),
        ["kWh"] = ("kilowatt hour", "kilowatt hours"), ["mAh"] = ("milliamp hour", "milliamp hours"),
        ["GHz"] = ("gigahertz", "gigahertz"), ["MHz"] = ("megahertz", "megahertz"), ["Hz"] = ("hertz", "hertz"),
        ["TB"] = ("terabyte", "terabytes"), ["GB"] = ("gigabyte", "gigabytes"), ["MB"] = ("megabyte", "megabytes"),
        ["KB"] = ("kilobyte", "kilobytes"), ["kB"] = ("kilobyte", "kilobytes"),
        ["kg"] = ("kilogram", "kilograms"), ["mg"] = ("milligram", "milligrams"), ["g"] = ("gram", "grams"),
        ["km"] = ("kilometer", "kilometers"), ["cm"] = ("centimeter", "centimeters"), ["mm"] = ("millimeter", "millimeters"),
        ["m"] = ("meter", "meters"), ["ml"] = ("milliliter", "milliliters"), ["mL"] = ("milliliter", "milliliters"),
        ["ms"] = ("millisecond", "milliseconds"), ["fps"] = ("frame per second", "frames per second"), ["px"] = ("pixel", "pixels"),
        ["kW"] = ("kilowatt", "kilowatts"), ["lb"] = ("pound", "pounds"), ["lbs"] = ("pound", "pounds"), ["oz"] = ("ounce", "ounces"),
        ["ft"] = ("foot", "feet"), ["min"] = ("minute", "minutes"), ["mins"] = ("minute", "minutes"),
        ["hr"] = ("hour", "hours"), ["hrs"] = ("hour", "hours"), ["sec"] = ("second", "seconds"), ["secs"] = ("second", "seconds"),
    };

    private static readonly Dictionary<char, string> VulgarFractions = new()
    {
        ['½'] = "a half", ['¼'] = "a quarter", ['¾'] = "three quarters", ['⅓'] = "a third", ['⅔'] = "two thirds",
    };

    private const string Months = "January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept|Sep|Oct|Nov|Dec";

    [GeneratedRegex(@"\bhttps?://(?:www\.)?")]
    private static partial Regex UrlSchemeRegex();

    [GeneratedRegex(@"\b([\w.+-]+)@([\w-]+(?:\.[\w-]+)+)")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b([A-Za-z]):\\(\S*[^\s.,;:!?)""'])?")]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"(?<![\w.])(?:e\.g\.|i\.e\.|etc\.|vs\.|approx\.|Dr\.|Mrs?\.|Ms\.|Prof\.|Sgt\.|Capt\.|Mt\.|Ave\.|Rd\.|Blvd\.|Ln\.|[Ff]ig\.|[Vv]ol\.|dept\.|[Ee]st\.|max\.|ref\.|[Nn]o\.(?=\s?\d)|St\.(?<saint>(?=\s[A-Z]))?)")]
    private static partial Regex AbbreviationRegex();

    // A file name, domain or web address: names joined by dots, ending in letters ("notes.txt", "github.com/x").
    [GeneratedRegex(@"(?<![\w.@/\\-])(?:[A-Za-z0-9_-]+\.)+[A-Za-z][A-Za-z0-9]*(?:/[\w./-]*[\w/])?")]
    private static partial Regex DottedNameRegex();

    [GeneratedRegex(@"\b(\d{4})-(\d{2})-(\d{2})\b")]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"(?<![\w/.])(\d{1,2})/(\d{1,2})(?:/(\d{4}|\d{2}))?(?![\w/])")]
    private static partial Regex SlashedDateRegex();

    [GeneratedRegex(@"(?<![\w.,-])(?:\+(\d{1,3})[\s-])?(\d{1,5}(?:[\s-]\d{1,5}){1,5})(?![\w.,-]?\d)")]
    private static partial Regex DigitGroupsRegex();

    [GeneratedRegex(@"(?<![\w.,:/–-])(\d{1,2}:\d{2}|\d+(?:\.\d+)?)\s?[-–—]\s?(\d{1,2}:\d{2}|\d+(?:\.\d+)?)(?![\d:]|[-–]\d)")]
    private static partial Regex RangeRegex();

    [GeneratedRegex(@"\b(" + Months + @")\.?\s+(\d{1,2})(?:st|nd|rd|th)?\b(?:,?\s+(\d{4})\b)?")]
    private static partial Regex MonthDayRegex();

    [GeneratedRegex(@"(?:\bthe\s+)?\b(\d{1,2})(?:st|nd|rd|th)?\s+(?:of\s+)?(" + Months + @")\b(?:,?\s+(\d{4})\b)?")]
    private static partial Regex DayMonthRegex();

    [GeneratedRegex(@"\b((?i:in|since|from|until|by|of|during|before|after)|" + Months + @")\s+(1\d{3}|20\d{2})\b(?![\d%]|[.,]\d)")]
    private static partial Regex YearAfterWordRegex();

    [GeneratedRegex(@"\b(\d{1,2}):(\d{2})\b(?:\s?([AaPp])\.?[Mm]\b\.?)?")]
    private static partial Regex ClockTimeRegex();

    [GeneratedRegex(@"\b(\d{1,2})\s?([AaPp])\.?[Mm]\b\.?")]
    private static partial Regex HourWithMeridiemRegex();

    [GeneratedRegex(@"(?<![\w$])([-−])?(US\$|[$€£¥₹])\s?(\d{1,3}(?:,\d{3})+|\d+)(?:\.(\d+))?(?:\s?(k|K|mn|m|M|bn|B|tn|T|thousand|million|billion|trillion)\b)?")]
    private static partial Regex MoneyRegex();

    [GeneratedRegex(@"\b(\d+)\s?¢")]
    private static partial Regex CentsRegex();

    [GeneratedRegex(@"(\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s?%")]
    private static partial Regex PercentRegex();

    [GeneratedRegex(@"(?<!\w)([-−])?(\d+(?:\.\d+)?)\s?°(?:\s?([CF])\b)?")]
    private static partial Regex TemperatureRegex();

    [GeneratedRegex(@"(?<![\w.])(\d{1,3}(?:,\d{3})+|\d+(?:\.\d+)?)\s?(km/h|mph|kWh|mAh|GHz|MHz|Hz|TB|GB|MB|KB|kB|kg|mg|km|cm|mm|ml|mL|ms|fps|px|kW|lbs|lb|oz|ft|mins|min|hrs|hr|secs|sec|g|m)(?![\w/])")]
    private static partial Regex UnitRegex();

    [GeneratedRegex(@"\b[vV](\d+(?:\.\d+)+)\b")]
    private static partial Regex VersionRegex();

    [GeneratedRegex(@"(?<![\w.])\d+(?:\.\d+){2,}(?![\w.]?\d)")]
    private static partial Regex DottedNumberRegex();

    [GeneratedRegex(@"\b(\d+)(?:st|nd|rd|th)\b")]
    private static partial Regex OrdinalRegex();

    [GeneratedRegex(@"#(\d+)\b")]
    private static partial Regex HashNumberRegex();

    // A code mixing letters and digits: "AB-4471-Z", "B12", "MP4", "COVID-19".
    [GeneratedRegex(@"(?<![\w.-])(?=[A-Za-z0-9-]*\d)(?=[A-Za-z0-9-]*[A-Za-z])[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*(?![\w-])")]
    private static partial Regex CodeRegex();

    [GeneratedRegex(@"[A-Za-z]+|\d+")]
    private static partial Regex CodePartRegex();

    [GeneratedRegex(@"(?:(\d+)\s?)?([½¼¾⅓⅔])")]
    private static partial Regex VulgarFractionRegex();

    [GeneratedRegex(@"(?<=\d)\s?[×x]\s?(?=\d)")]
    private static partial Regex TimesBetweenNumbersRegex();

    [GeneratedRegex(@"\s?[±×≥≤~≈→]\s?|\s[<>&]\s|(?<=\s)[<>](?=\s?\d)|\s?\+\s?")]
    private static partial Regex SymbolRegex();

    [GeneratedRegex(@"\s?(?:>|›|→)\s?(?=[A-Za-z])")]
    private static partial Regex MenuArrowRegex();

    [GeneratedRegex(@"(?<![\w)])[-−](?=\d)")]
    private static partial Regex MinusRegex();

    [GeneratedRegex(@"(?<![\w.])(?:\d{1,3}(?:,\d{3})+|\d+)(?:\.\d+)?(?![\w])")]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@" {2,}")]
    private static partial Regex MultipleSpacesRegex();
}
