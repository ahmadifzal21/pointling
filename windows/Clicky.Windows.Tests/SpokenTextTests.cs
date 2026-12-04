using System.Globalization;
using Clicky.Windows.Voice;

namespace Clicky.Windows.Tests;

public class SpokenTextTests
{
    [Theory]
    // Money: the "$1,249.99 → 12.49" misread, cents, scales, other currencies, a minus.
    [InlineData("That flight costs $1,249.99 with taxes.", "That flight costs one thousand two hundred forty nine dollars and ninety nine cents with taxes.")]
    [InlineData("The plan costs $9.99 a month.", "The plan costs nine dollars and ninety nine cents a month.")]
    [InlineData("Shares closed at $0.07.", "Shares closed at seven cents.")]
    [InlineData("The refund of $42.00 is on its way.", "The refund of forty two dollars is on its way.")]
    [InlineData("It's $1 or $1.01.", "It's one dollar or one dollar and one cent.")]
    [InlineData("We raised €3.5bn last year.", "We raised three point five billion euros last year.")]
    [InlineData("She earns $85k a year.", "She earns eighty five thousand dollars a year.")]
    [InlineData("The house sold for £3.2m.", "The house sold for three point two million pounds.")]
    [InlineData("A budget of US$4.2 million.", "A budget of four point two million dollars.")]
    [InlineData("Revenue hit $2.3B, and $1T later.", "Revenue hit two point three billion dollars, and one trillion dollars later.")]
    [InlineData("Your balance is -£12.50.", "Your balance is minus twelve pounds and fifty pence.")]
    [InlineData("Coffee is £3.01 or ¥500 or ₹80.", "Coffee is three pounds and one penny or five hundred yen or eighty rupees.")]
    [InlineData("€2K, €3 thousand, €4M, €5mn, €6 billion.", "two thousand euros, three thousand euros, four million euros, five million euros, six billion euros.")]
    [InlineData("Tip $0.5 more.", "Tip zero point five dollars more.")]
    [InlineData("It costs 50¢ or 1¢.", "It costs fifty cents or one cent.")]
    // Percents and temperatures.
    [InlineData("Your battery is at 37% and charging.", "Your battery is at thirty seven percent and charging.")]
    [InlineData("Sales rose 3.5%, then 1,000%.", "Sales rose three point five percent, then one thousand percent.")]
    [InlineData("Tonight it will drop to -12°C.", "Tonight it will drop to minus twelve degrees Celsius.")]
    [InlineData("Bake at 350°F, turn it 1° or 45°.", "Bake at three hundred fifty degrees Fahrenheit, turn it one degree or forty five degrees.")]
    // Ranges, times, dates.
    [InlineData("Delivery takes 3-5 working days.", "Delivery takes three to five working days.")]
    [InlineData("Your slot is 14:00-16:00 tomorrow.", "Your slot is fourteen hundred to sixteen hundred tomorrow.")]
    [InlineData("The 2019-2023 figures are in.", "The twenty nineteen to twenty twenty three figures are in.")]
    [InlineData("The train leaves at 07:05, back by 10:00.", "The train leaves at seven oh five, back by ten o'clock.")]
    [InlineData("The meeting starts at 3:45 PM or 9:00 a.m.", "The meeting starts at three forty five P M or nine A M")]
    [InlineData("Delivery from 8am to 6 pm.", "Delivery from eight A M to six P M")]
    [InlineData("The warranty expires on 2027-06-30.", "The warranty expires on June thirtieth, twenty twenty seven.")]
    [InlineData("Not dates: 2027-00-10, 2027-05-00, 2027-05-32.", "Not dates: two zero two seven, zero zero, one zero, two zero two seven, zero five, zero zero, two zero two seven, zero five, three two.")]
    [InlineData("Not a date: 2027-13-45.", "Not a date: two zero two seven, one three, four five.")]
    [InlineData("Your appointment is March 14, 2026, or May 3rd.", "Your appointment is March fourteenth, twenty twenty six, or May third.")]
    [InlineData("We moved in on 1 September 2024, due the 3rd of May.", "We moved in on the first of September twenty twenty four, due the third of May.")]
    [InlineData("Founded in 1905, rebuilt by 2000, closed in 2005 and in 2010.", "Founded in nineteen oh five, rebuilt by two thousand, closed in two thousand five and in twenty ten.")]
    [InlineData("Since 1900 and 1000.", "Since nineteen hundred and one thousand.")]
    // Phone and reference numbers.
    [InlineData("Call us on 020 7946 0018.", "Call us on zero two zero, seven nine four six, zero zero one eight.")]
    [InlineData("Dial +44 20 7946 0018 now.", "Dial plus four four, two zero, seven nine four six, zero zero one eight now.")]
    [InlineData("Order 2026-118-4409 has shipped.", "Order two zero two six, one one eight, four four zero nine has shipped.")]
    [InlineData("Seats 12 15 and 1000-5000.", "Seats twelve fifteen and one thousand to five thousand.")]
    [InlineData("Your order number is 48213907 or 0042.", "Your order number is four eight two one three nine zero seven or zero zero four two.")]
    [InlineData("Ticket #4471 beats #1.", "Ticket number four four seven one beats number one.")]
    [InlineData("Your booking reference is AB-4471-Z.", "Your booking reference is A B four four seven one Z.")]
    [InlineData("Gate B12, seat 14C, code SAVE-20, part 07-X.", "Gate B twelve, seat fourteen C, code SAVE twenty, part zero seven X.")]
    [InlineData("Your 6.1-inch model.", "Your six point one-inch model.")] // A decimal's tail isn't a code.
    [InlineData("A 1,000,000,000,000,000 row table.", "A one thousand trillion row table.")]
    [InlineData("A 12345678901234567 digit id.", "A one two three four five six seven eight nine zero one two three four five six seven digit id.")]
    // Versions, IP addresses, files, web addresses, paths.
    [InlineData("Please update to v2.4.1 first.", "Please update to version two point four point one first.")]
    [InlineData("Version 3.10 fixed it, and 1.2.3 too.", "Version three point one zero fixed it, and one point two point three too.")]
    [InlineData("The router is at 192.168.1.1.", "The router is at one hundred ninety two dot one hundred sixty eight dot one dot one.")]
    [InlineData("The file is called report_final_v3.pdf.", "The file is called report underscore final underscore v three dot pdf.")]
    [InlineData("Go to https://www.github.com/anthropics/docs for it.", "Go to github dot com slash anthropics slash docs for it.")]
    [InlineData("Send it to support@example.com.", "Send it to support at example dot com.")]
    [InlineData(@"Your file is saved in C:\Users\Dell\notes.txt.", "Your file is saved in C colon backslash Users backslash Dell backslash notes dot txt.")]
    [InlineData(@"Open c:\ first.", "Open C colon backslash first.")]
    [InlineData("It's the U.S. version.", "It's the U.S. version.")]
    // Abbreviations.
    [InlineData("Dr. Patel lives on Main St.", "Doctor Patel lives on Main Street.")]
    [InlineData("The St. James branch is closed.", "The Saint James branch is closed.")]
    [InlineData("Mr. and Mrs. Clarke met Ms. Lopez and Prof. Nguyen.", "Mister and Missus Clarke met Miz Lopez and Professor Nguyen.")]
    [InlineData("Sgt. and Capt. climbed Mt. Fuji via Oak Ave. and Park Rd. and Sunset Blvd. and Church Ln. today.",
        "Sergeant and Captain climbed Mount Fuji via Oak Avenue and Park Road and Sunset Boulevard and Church Lane today.")]
    [InlineData("See fig. 3, Fig. 4, vol. 2, Vol. 3 of the dept. report, est. cost, Est. time, max. load, ref. no. 7 and No. 8.",
        "See figure three, figure four, volume two, volume three of the department report, estimated cost, estimated time, maximum load, reference number seven and number eight.")]
    [InlineData("Bring ID, i.e. a passport, e.g. this one, approx. 2 vs. 3, etc.", "Bring ID, that is a passport, for example this one, approximately two versus three, et cetera.")]
    // Units, ordinals, fractions, symbols.
    [InlineData("The parcel weighs 2.4 kg and 1 kg.", "The parcel weighs two point four kilograms and one kilogram.")]
    [InlineData("Mt. Everest is 8,849 m high; drive at 80-100 km/h.", "Mount Everest is eight thousand eight hundred forty nine meters high; drive at eighty to one hundred kilometers per hour.")]
    [InlineData("It takes 30 min and has 500GB.", "It takes thirty minutes and has five hundred gigabytes.")]
    [InlineData("This is your 3rd reminder, the 21st and 22nd and 100th.", "This is your third reminder, the twenty first and twenty second and one hundredth.")]
    [InlineData("Take the 1st, 5th, 8th, 9th, 12th or 20th.", "Take the first, fifth, eighth, ninth, twelfth or twentieth.")]
    [InlineData("Only 1/4 of seats, 3/4 full, 1/2 or 2/3 or 3/8 done.", "Only one quarter of seats, three quarters full, one half or two thirds or three eighths done.")]
    [InlineData("Add 1½ cups and ¾ of a lemon.", "Add one and a half cups and three quarters of a lemon.")]
    [InlineData("The room is 3 × 4 metres, 2 ± 1, a×b.", "The room is three by four metres, two plus or minus one, a times b.")]
    [InlineData("Press Ctrl+Shift+P, then the + button.", "Press Ctrl plus Shift plus P, then the plus button.")]
    [InlineData("Must be < 100, > 5, ≥ 2, ≤ 9, ~20 or ≈ 4, A → 3, R & D.", "Must be less than one hundred, more than five, at least two, at most nine, about twenty or about four, A to three, R and D.")]
    [InlineData("Go to Settings > System › Display → Night light.", "Go to Settings, System, Display, Night light.")]
    [InlineData("Write C++ or C# code 24/7.", "Write C plus plus or C sharp code twenty four seven.")]
    [InlineData("It was -7 at 1,249 rows.", "It was minus seven at one thousand two hundred forty nine rows.")]
    [InlineData("Plain words stay as they are.", "Plain words stay as they are.")]
    public void AnEnglishLine_IsSpokenAsWords(string text, string spoken) =>
        Assert.Equal(spoken, KokoroLocalSpeaker.PrepareForSpeech(text, "af_sol"));

    [Theory]
    [InlineData("en-GB", "Due 14/03/2026 or 03/04/26.", "Due the fourteenth of March twenty twenty six or the third of April twenty twenty six.")]
    [InlineData("en-US", "Due 03/14/2026 or 03/14.", "Due March fourteenth, twenty twenty six or March fourteenth.")]
    [InlineData("en-US", "Due 14/03/2026.", "Due the fourteenth of March twenty twenty six.")] // Only a date the UK way round.
    [InlineData("en-GB", "Due 03/14/2026.", "Due March fourteenth, twenty twenty six.")] // Only a date the US way round.
    [InlineData("en-US", "A 16/90 split.", "A sixteen/ninety split.")] // Neither way a date: left alone.
    [InlineData("en-GB", "Shipped: 09/10.", "Shipped: the ninth of October.")] // A leading zero: a date, not nine tenths.
    public void ASlashedDate_ReadsInThePCsOrder(string culture, string text, string spoken)
    {
        CultureInfo before = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = new CultureInfo(culture);
        try { Assert.Equal(spoken, KokoroLocalSpeaker.PrepareForSpeech(text, "bf_emma")); }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void AnotherLanguagesVoice_ReadsTheTextAsItIs() =>
        Assert.Equal("价格是 $1,249.99", KokoroLocalSpeaker.PrepareForSpeech("价格是 $1,249.99", "zf_xiaobei"));

    [Fact]
    public void TheDefaultVoice_IsEnglish() =>
        Assert.Equal("thirty seven percent", KokoroLocalSpeaker.PrepareForSpeech("37%"));
}
