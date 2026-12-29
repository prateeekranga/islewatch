using System.Globalization;
using System.Text.RegularExpressions;

namespace Islewatch.Core.Search;

public sealed record CalculationResult(
    string Expression,
    string FormattedValue,
    double NumericValue,
    string? Unit = null);

/// <summary>
/// Zero-dependency, instant offline calculator & unit converter (PRD §6.4, SRC-6).
/// Handles +, -, *, /, unicode × ÷ −, ^, brackets, percentages ("15% of 2400", "200 + 15%"),
/// and common unit conversions (length, weight, temperature, data, speed, volume, time).
/// </summary>
public static partial class OfflineCalculator
{
    public static CalculationResult? TryEvaluate(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return null;
        }

        var trimmed = input.Trim();

        // 1. Unit conversion: "<number> <fromUnit> in|to <toUnit>"
        if (TryConvertUnit(trimmed, out var conversion))
        {
            return conversion;
        }

        // 2. "X% of Y"
        var pctOf = PercentOfRegex().Match(trimmed);
        if (pctOf.Success &&
            double.TryParse(pctOf.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var pct) &&
            double.TryParse(pctOf.Groups[2].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var total))
        {
            var val = (pct / 100.0) * total;
            return new CalculationResult(trimmed, FormatNumber(val), val);
        }

        // 3. Arithmetic expression (must contain at least one operator or percentage to avoid firing on plain numbers)
        var normalized = NormalizeArithmetic(trimmed);
        if (!LooksLikeMathExpression(normalized))
        {
            return null;
        }

        try
        {
            var parser = new ExpressionParser(normalized);
            var value = parser.Parse();
            if (!parser.IsAtEnd || double.IsNaN(value) || double.IsInfinity(value))
            {
                return null;
            }
            return new CalculationResult(trimmed, FormatNumber(value), value);
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizeArithmetic(string s)
    {
        var normalized = s
            .Replace('×', '*')
            .Replace('÷', '/')
            .Replace('−', '-')
            .Replace('–', '-')
            .Replace(",", "");

        // Expand "A + B%" -> "A + (A * B / 100)" and "A - B%" -> "A - (A * B / 100)"
        normalized = RelativePercentRegex().Replace(normalized, m =>
            $"({m.Groups[1].Value} {m.Groups[2].Value} ({m.Groups[1].Value} * {m.Groups[3].Value} / 100))");

        // Remaining standalone "N%" -> "(N / 100)"
        normalized = StandalonePercentRegex().Replace(normalized, "($1 / 100)");

        return normalized;
    }

    private static bool LooksLikeMathExpression(string s)
    {
        bool hasDigit = false;
        bool hasOp = false;
        foreach (var ch in s)
        {
            if (char.IsDigit(ch)) hasDigit = true;
            else if (ch is '+' or '-' or '*' or '/' or '^') hasOp = true;
            else if (ch is not ('(' or ')' or '.' or ' ')) return false;
        }
        return hasDigit && hasOp;
    }

    private static bool TryConvertUnit(string input, out CalculationResult? result)
    {
        result = null;
        var m = UnitConversionRegex().Match(input);
        if (!m.Success)
        {
            return false;
        }

        if (!double.TryParse(m.Groups[1].Value.Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
        {
            return false;
        }

        var from = CanonicalUnit(m.Groups[2].Value);
        var to = CanonicalUnit(m.Groups[3].Value);
        if (from is null || to is null)
        {
            return false;
        }

        // Temperature special cases
        if (from is "c" or "f" or "k" && to is "c" or "f" or "k")
        {
            double celsius = from switch
            {
                "c" => val,
                "f" => (val - 32.0) * 5.0 / 9.0,
                "k" => val - 273.15,
                _ => double.NaN
            };
            double converted = to switch
            {
                "c" => celsius,
                "f" => (celsius * 9.0 / 5.0) + 32.0,
                "k" => celsius + 273.15,
                _ => double.NaN
            };
            var label = to switch { "c" => "°C", "f" => "°F", _ => "K" };
            result = new CalculationResult(input, $"{FormatNumber(converted)} {label}", converted, label);
            return true;
        }

        if (LinearUnits.TryGetValue(from, out var fromDef) &&
            LinearUnits.TryGetValue(to, out var toDef) &&
            fromDef.Dimension == toDef.Dimension)
        {
            var converted = val * fromDef.ToBase / toDef.ToBase;
            result = new CalculationResult(input, $"{FormatNumber(converted)} {toDef.Display}", converted, toDef.Display);
            return true;
        }

        return false;
    }

    private static string? CanonicalUnit(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "mm" or "millimeter" or "millimeters" or "millimetre" or "millimetres" => "mm",
        "cm" or "centimeter" or "centimeters" or "centimetre" or "centimetres" => "cm",
        "m" or "meter" or "meters" or "metre" or "metres" => "m",
        "km" or "kilometer" or "kilometers" or "kilometre" or "kilometres" => "km",
        "in" or "inch" or "inches" => "in",
        "ft" or "foot" or "feet" => "ft",
        "yd" or "yard" or "yards" => "yd",
        "mi" or "mile" or "miles" => "mi",

        "mg" or "milligram" or "milligrams" => "mg",
        "g" or "gram" or "grams" => "g",
        "kg" or "kilogram" or "kilograms" => "kg",
        "oz" or "ounce" or "ounces" => "oz",
        "lb" or "lbs" or "pound" or "pounds" => "lb",

        "ml" or "milliliter" or "milliliters" or "millilitre" or "millilitres" => "ml",
        "l" or "liter" or "liters" or "litre" or "litres" => "l",
        "cup" or "cups" => "cup",
        "gal" or "gallon" or "gallons" => "gal",

        "c" or "°c" or "celsius" => "c",
        "f" or "°f" or "fahrenheit" => "f",
        "k" or "kelvin" => "k",

        "b" or "byte" or "bytes" => "b",
        "kb" => "kb",
        "mb" => "mb",
        "gb" => "gb",
        "tb" => "tb",

        "kph" or "km/h" or "kmh" => "kph",
        "mph" => "mph",
        "m/s" => "ms",

        "s" or "sec" or "secs" or "second" or "seconds" => "s",
        "min" or "mins" or "minute" or "minutes" => "min",
        "h" or "hr" or "hrs" or "hour" or "hours" => "h",
        "d" or "day" or "days" => "d",

        _ => null
    };

    private static readonly Dictionary<string, (string Dimension, double ToBase, string Display)> LinearUnits = new()
    {
        ["mm"] = ("length", 0.001, "mm"),
        ["cm"] = ("length", 0.01, "cm"),
        ["m"] = ("length", 1.0, "m"),
        ["km"] = ("length", 1000.0, "km"),
        ["in"] = ("length", 0.0254, "in"),
        ["ft"] = ("length", 0.3048, "ft"),
        ["yd"] = ("length", 0.9144, "yd"),
        ["mi"] = ("length", 1609.344, "mi"),

        ["mg"] = ("mass", 0.001, "mg"),
        ["g"] = ("mass", 1.0, "g"),
        ["kg"] = ("mass", 1000.0, "kg"),
        ["oz"] = ("mass", 28.349523125, "oz"),
        ["lb"] = ("mass", 453.59237, "lb"),

        ["ml"] = ("volume", 0.001, "mL"),
        ["l"] = ("volume", 1.0, "L"),
        ["cup"] = ("volume", 0.2365882365, "cups"),
        ["gal"] = ("volume", 3.785411784, "gal"),

        ["b"] = ("data", 1.0, "B"),
        ["kb"] = ("data", 1024.0, "KB"),
        ["mb"] = ("data", 1024.0 * 1024.0, "MB"),
        ["gb"] = ("data", 1024.0 * 1024.0 * 1024.0, "GB"),
        ["tb"] = ("data", 1024.0 * 1024.0 * 1024.0 * 1024.0, "TB"),

        ["ms"] = ("speed", 1.0, "m/s"),
        ["kph"] = ("speed", 1000.0 / 3600.0, "km/h"),
        ["mph"] = ("speed", 1609.344 / 3600.0, "mph"),

        ["s"] = ("time", 1.0, "s"),
        ["min"] = ("time", 60.0, "min"),
        ["h"] = ("time", 3600.0, "h"),
        ["d"] = ("time", 86400.0, "days")
    };

    private static string FormatNumber(double value)
    {
        var rounded = Math.Round(value, 6);
        if (Math.Abs(rounded - Math.Truncate(rounded)) < 1e-9)
        {
            return ((long)Math.Truncate(rounded)).ToString(CultureInfo.InvariantCulture);
        }
        return rounded.ToString("0.######", CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"^\s*([+-]?\d+(?:\.\d+)?)\s*%\s+of\s+([+-]?[\d,]+(?:\.\d+)?)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PercentOfRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s*([+-])\s*(\d+(?:\.\d+)?)%")]
    private static partial Regex RelativePercentRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)%")]
    private static partial Regex StandalonePercentRegex();

    [GeneratedRegex(@"^\s*([+-]?[\d,]+(?:\.\d+)?)\s*([a-zA-Z°/]+)\s+(?:in|to|as)\s+([a-zA-Z°/]+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UnitConversionRegex();

    private ref struct ExpressionParser(string text)
    {
        private readonly string _text = text;
        private int _pos = 0;

        public bool IsAtEnd
        {
            get
            {
                SkipWhitespace();
                return _pos >= _text.Length;
            }
        }

        public double Parse() => ParseAddSub();

        private double ParseAddSub()
        {
            double left = ParseMulDiv();
            while (true)
            {
                SkipWhitespace();
                if (Match('+')) left += ParseMulDiv();
                else if (Match('-')) left -= ParseMulDiv();
                else break;
            }
            return left;
        }

        private double ParseMulDiv()
        {
            double left = ParsePower();
            while (true)
            {
                SkipWhitespace();
                if (Match('*')) left *= ParsePower();
                else if (Match('/'))
                {
                    var right = ParsePower();
                    if (Math.Abs(right) < double.Epsilon) throw new DivideByZeroException();
                    left /= right;
                }
                else break;
            }
            return left;
        }

        private double ParsePower()
        {
            double left = ParseUnary();
            SkipWhitespace();
            if (Match('^'))
            {
                return Math.Pow(left, ParsePower());
            }
            return left;
        }

        private double ParseUnary()
        {
            SkipWhitespace();
            if (Match('+')) return ParseUnary();
            if (Match('-')) return -ParseUnary();
            return ParsePrimary();
        }

        private double ParsePrimary()
        {
            SkipWhitespace();
            if (Match('('))
            {
                var inner = ParseAddSub();
                SkipWhitespace();
                if (!Match(')')) throw new FormatException("Missing ')'");
                return inner;
            }

            int start = _pos;
            while (_pos < _text.Length && (char.IsDigit(_text[_pos]) || _text[_pos] == '.'))
            {
                _pos++;
            }

            if (_pos == start) throw new FormatException("Expected number");
            return double.Parse(_text.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture);
        }

        private bool Match(char expected)
        {
            if (_pos < _text.Length && _text[_pos] == expected)
            {
                _pos++;
                return true;
            }
            return false;
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos])) _pos++;
        }
    }
}
