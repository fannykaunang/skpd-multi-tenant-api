using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ExCSS;
using skpd_multi_tenant_api.Models;

namespace skpd_multi_tenant_api.Services;

public interface ICustomCssValidationService
{
    CustomCssValidationResult ValidateAndCompile(string? sourceCss);
}

public sealed partial class CustomCssValidationService : ICustomCssValidationService
{
    public const string TenantScope = "[data-tenant-public-root]";
    private const int MaxSourceBytes = 10 * 1024;
    private const int MaxCompiledBytes = 20 * 1024;
    private const int MaxRules = 80;
    private const int MaxSelectors = 160;
    private const int MaxDeclarations = 300;
    private const int MaxDepth = 2;
    private const int MaxSelectorLength = 180;
    private const int MaxValueLength = 240;

    private static readonly HashSet<string> SafeElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "article", "aside", "button", "div", "footer", "form", "h1", "h2", "h3", "h4", "h5", "h6",
        "header", "img", "input", "label", "li", "main", "nav", "ol", "p", "section", "span", "strong", "ul"
    };

    private static readonly HashSet<string> SafeAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "aria-current", "aria-expanded", "data-state", "role", "type"
    };

    private static readonly HashSet<string> SafePseudoClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "hover", "focus", "focus-visible", "active", "disabled"
    };

    private static readonly HashSet<string> AllowedProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "color", "background-color", "border-color", "border-top-color", "border-right-color", "border-bottom-color", "border-left-color", "outline-color",
        "font-size", "font-weight", "font-style", "line-height", "letter-spacing", "text-align", "text-decoration", "text-transform",
        "border-width", "border-top-width", "border-right-width", "border-bottom-width", "border-left-width",
        "border-style", "border-top-style", "border-right-style", "border-bottom-style", "border-left-style",
        "border-radius", "border-top-left-radius", "border-top-right-radius", "border-bottom-right-radius", "border-bottom-left-radius",
        "margin-top", "margin-right", "margin-bottom", "margin-left", "padding-top", "padding-right", "padding-bottom", "padding-left",
        "gap", "row-gap", "column-gap", "display", "flex-direction", "flex-wrap", "justify-content", "align-items", "align-content",
        "grid-template-columns", "grid-column", "grid-row", "box-shadow"
    };

    private static readonly StylesheetParser Parser = new(
        includeUnknownRules: true,
        includeUnknownDeclarations: true,
        tolerateInvalidSelectors: false,
        tolerateInvalidValues: false,
        tolerateInvalidConstraints: false,
        preserveComments: false,
        preserveDuplicateProperties: true);

    public CustomCssValidationResult ValidateAndCompile(string? sourceCss)
    {
        var source = sourceCss ?? string.Empty;
        var result = new CustomCssValidationResult { SourceCss = source };
        result.Summary.SourceBytes = Encoding.UTF8.GetByteCount(source);

        if (result.Summary.SourceBytes > MaxSourceBytes)
            return Fail(result, "custom_css_too_large", $"CSS melebihi batas {MaxSourceBytes} byte.");

        var structuralError = ValidateStructure(source);
        if (structuralError is not null)
        {
            result.Errors.Add(structuralError);
            return result;
        }

        Stylesheet sheet;
        try
        {
            sheet = Parser.Parse(source);
        }
        catch
        {
            return Fail(result, "custom_css_invalid", "CSS tidak dapat diparse.");
        }

        var rules = new List<(IRule Rule, int Depth)>();
        CollectRules(sheet.Children.OfType<IRule>(), 1, rules);
        result.Summary.RuleCount = rules.Count;
        result.Summary.MaxNestingDepth = rules.Count == 0 ? 0 : rules.Max(item => item.Depth);
        if (rules.Count > MaxRules || result.Summary.MaxNestingDepth > MaxDepth)
            return Fail(result, "custom_css_complexity_exceeded", "Kompleksitas rule atau nesting CSS melebihi batas.");

        foreach (var (rule, _) in rules)
        {
            if (rule.Type is not RuleType.Style and not RuleType.Media and not RuleType.Supports)
                AddError(result, "custom_css_at_rule_not_allowed", $"At-rule {rule.Type} tidak diizinkan.", source, rule.Text);

            if (rule is IConditionRule condition && !ValidateCondition(condition))
                AddError(result, "custom_css_at_rule_not_allowed", "Kondisi at-rule tidak aman atau tidak didukung.", source, condition.ConditionText);
        }

        var styleRules = rules.Select(item => item.Rule).OfType<IStyleRule>().ToList();
        foreach (var styleRule in styleRules)
        {
            ValidateSelector(styleRule.Selector, styleRule.SelectorText, source, result);
            result.Summary.SelectorCount += styleRule.Selector is ListSelector list ? list.Length : 1;

            foreach (var declaration in styleRule.Style)
            {
                result.Summary.DeclarationCount++;
                if (declaration.IsImportant)
                    AddError(result, "custom_css_property_not_allowed", "!important tidak diizinkan.", source, declaration.Name, property: declaration.Name);
                else if (!AllowedProperties.Contains(declaration.Name) || !ValidateValue(declaration.Name, declaration.Value))
                    AddError(result, "custom_css_property_not_allowed", $"Property atau value '{declaration.Name}' tidak diizinkan.", source, declaration.Name, property: declaration.Name);
            }

            if (styleRule.Style.Length == 0)
                AddError(result, "custom_css_invalid", "Rule CSS tidak memiliki declaration valid.", source, styleRule.SelectorText, selector: styleRule.SelectorText);
        }

        if (result.Summary.SelectorCount > MaxSelectors || result.Summary.DeclarationCount > MaxDeclarations)
            AddError(result, "custom_css_complexity_exceeded", "Jumlah selector atau declaration melebihi batas.", source, string.Empty);

        if (result.Errors.Count > 0)
            return result;

        foreach (var styleRule in styleRules)
            styleRule.Selector = BuildScopedSelector(styleRule.Selector);

        var compiled = sheet.ToCss().Trim();
        var compiledBytes = Encoding.UTF8.GetByteCount(compiled);
        result.Summary.CompiledBytes = compiledBytes;
        if (compiledBytes > MaxCompiledBytes || !ValidateCompiledOutput(compiled, result.Summary))
            return Fail(result, "custom_css_invalid", "Compiled CSS gagal pemeriksaan keselamatan akhir.");

        result.Valid = true;
        result.CompiledCss = compiled;
        result.CssHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(compiled))).ToLowerInvariant();
        return result;
    }

    private static CustomCssValidationResult Fail(CustomCssValidationResult result, string code, string message)
    {
        result.Valid = false;
        result.Errors.Add(new CustomCssValidationError { Code = code, Message = message });
        return result;
    }

    private static void CollectRules(IEnumerable<IRule> source, int depth, List<(IRule Rule, int Depth)> target)
    {
        foreach (var rule in source)
        {
            target.Add((rule, depth));
            if (rule is IGroupingRule grouping)
                CollectRules(grouping.Rules, depth + 1, target);
        }
    }

    private static CustomCssValidationError? ValidateStructure(string source)
    {
        var braces = 0;
        var line = 1;
        var column = 0;
        var comment = false;
        char quote = '\0';

        for (var i = 0; i < source.Length; i++)
        {
            var current = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';
            column++;
            if (current == '\n') { line++; column = 0; }
            if (current < 0x20 && current is not '\r' and not '\n' and not '\t')
                return ErrorAt("custom_css_invalid", "Control character tidak diizinkan.", line, column);
            if (current is '<' or '>')
                return ErrorAt("custom_css_invalid", "Karakter markup tidak diizinkan.", line, column);
            if (comment)
            {
                if (current == '*' && next == '/') { comment = false; i++; column++; }
                continue;
            }
            if (quote != '\0')
            {
                if (current == '\\') { i++; column++; continue; }
                if (current == quote) quote = '\0';
                continue;
            }
            if (current == '/' && next == '*') { comment = true; i++; column++; continue; }
            if (current is '\'' or '"') { quote = current; continue; }
            if (current == '{') braces++;
            if (current == '}' && --braces < 0)
                return ErrorAt("custom_css_invalid", "Kurung kurawal penutup tidak berpasangan.", line, column);
        }

        return braces == 0 && quote == '\0' && !comment
            ? null
            : ErrorAt("custom_css_invalid", "CSS memiliki block, string, atau comment yang tidak tertutup.", line, Math.Max(column, 1));
    }

    private static bool ValidateCondition(IConditionRule condition)
    {
        var value = condition.ConditionText.Trim();
        if (value.Length is 0 or > MaxValueLength || HasDangerousValueToken(value)) return false;
        if (condition.Type == RuleType.Supports)
            return AllowedProperties.Any(property => value.Contains(property, StringComparison.OrdinalIgnoreCase));
        return condition.Type == RuleType.Media && MediaConditionPattern().IsMatch(value);
    }

    private static void ValidateSelector(ISelector selector, string selectorText, string source, CustomCssValidationResult result)
    {
        if (selectorText.Length > MaxSelectorLength)
        {
            AddError(result, "custom_css_selector_not_allowed", "Selector terlalu panjang.", source, selectorText, selector: selectorText);
            return;
        }

        var lowered = selectorText.ToLowerInvariant();
        if (lowered.Contains(TenantScope, StringComparison.OrdinalIgnoreCase) ||
            lowered.Contains("/tenant-site", StringComparison.Ordinal) ||
            lowered.Contains(".admin", StringComparison.Ordinal) || lowered.Contains("#admin", StringComparison.Ordinal) ||
            lowered.Contains(".auth", StringComparison.Ordinal) || lowered.Contains("#auth", StringComparison.Ordinal))
        {
            AddError(result, "custom_css_selector_not_allowed", "Selector mencoba mengakses scope internal.", source, selectorText, selector: selectorText);
            return;
        }

        if (!ValidateSelectorNode(selector))
            AddError(result, "custom_css_selector_not_allowed", "Selector tidak termasuk selector public-safe.", source, selectorText, selector: selectorText);
    }

    private static bool ValidateSelectorNode(ISelector selector)
    {
        return selector switch
        {
            TypeSelector type => SafeElements.Contains(type.Name),
            ClassSelector => true,
            IdSelector => true,
            AttrSelectorBase attribute => SafeAttributes.Contains(attribute.Attribute),
            PseudoClassSelector pseudo => SafePseudoClasses.Contains(pseudo.Class),
            FirstChildSelector or LastChildSelector => true,
            ChildSelector child => NthChildPattern().IsMatch(child.Text),
            CompoundSelector compound => compound.All(ValidateSelectorNode),
            ListSelector list => list.Length > 0 && list.All(ValidateSelectorNode),
            ComplexSelector complex => complex.All(item => ValidateSelectorNode(item.Selector)),
            AllSelector or PseudoElementSelector or UnknownSelector or NotSelector or HasSelector or MatchesSelector => false,
            _ => false
        };
    }

    private static ISelector BuildScopedSelector(ISelector selector)
    {
        var scoped = new ListSelector();
        var selectors = selector is ListSelector list ? list.Cast<ISelector>() : [selector];
        foreach (var item in selectors)
        {
            var parsed = Parser.ParseSelector($"{TenantScope} {item.Text}")
                ?? throw new InvalidOperationException("Gagal membangun selector tenant-scoped.");
            scoped.Add(parsed);
        }
        return scoped.Length == 1 ? scoped[0] : scoped;
    }

    private static bool ValidateValue(string property, string value)
    {
        if (value.Length is 0 or > MaxValueLength || HasDangerousValueToken(value)) return false;
        var normalized = value.Trim().ToLowerInvariant();

        if (property.EndsWith("color", StringComparison.OrdinalIgnoreCase))
            return ColorPattern().IsMatch(normalized);
        if (property == "display")
            return normalized is "block" or "inline" or "inline-block" or "flex" or "inline-flex" or "grid" or "inline-grid";
        if (property == "font-weight")
            return normalized is "normal" or "bold" or "bolder" or "lighter" || (int.TryParse(normalized, out var weight) && weight is >= 100 and <= 900 && weight % 100 == 0);
        if (property == "font-style") return normalized is "normal" or "italic" or "oblique";
        if (property == "text-align") return normalized is "left" or "right" or "center" or "justify" or "start" or "end";
        if (property == "text-decoration") return normalized is "none" or "underline" or "overline" or "line-through";
        if (property == "text-transform") return normalized is "none" or "capitalize" or "uppercase" or "lowercase";
        if (property.EndsWith("style", StringComparison.OrdinalIgnoreCase)) return normalized is "none" or "solid" or "dashed" or "dotted" or "double";
        if (property == "flex-direction") return normalized is "row" or "row-reverse" or "column" or "column-reverse";
        if (property == "flex-wrap") return normalized is "nowrap" or "wrap" or "wrap-reverse";
        if (property is "justify-content" or "align-items" or "align-content")
            return normalized is "normal" or "start" or "end" or "center" or "flex-start" or "flex-end" or "space-between" or "space-around" or "space-evenly" or "stretch";
        if (property == "grid-template-columns") return GridPattern().IsMatch(normalized) && !HasExcessiveNumber(normalized, 6);
        if (property is "grid-column" or "grid-row") return GridLinePattern().IsMatch(normalized);
        if (property == "box-shadow") return BoxShadowPattern().IsMatch(normalized) && !HasExcessiveNumber(normalized, 128);
        if (property == "line-height") return TryBoundedLength(normalized, 0, 4, allowUnitless: true, allowPercent: true);
        if (property == "font-size") return TryBoundedLength(normalized, 0.75, 4, allowPercent: true);
        if (property == "letter-spacing") return TryBoundedLength(normalized, -0.125, 0.5);
        return TryBoundedLengthList(normalized, 0, 8, allowPercent: true);
    }

    private static bool HasDangerousValueToken(string value)
    {
        var normalized = value.ToLowerInvariant();
        return normalized.Contains("url(", StringComparison.Ordinal) || normalized.Contains("@import", StringComparison.Ordinal) ||
               normalized.Contains("expression(", StringComparison.Ordinal) || normalized.Contains("var(", StringComparison.Ordinal) ||
               normalized.Contains("calc(", StringComparison.Ordinal) || normalized.Contains("javascript:", StringComparison.Ordinal) ||
               normalized.Contains("data:", StringComparison.Ordinal) || normalized.Contains("blob:", StringComparison.Ordinal) ||
               normalized.Contains("filesystem:", StringComparison.Ordinal) || normalized.Contains("/tenant-site", StringComparison.Ordinal) ||
               normalized.Contains("!important", StringComparison.Ordinal) || normalized.Contains('<') || normalized.Contains('>');
    }

    private static bool TryBoundedLengthList(string value, double minimum, double maximum, bool allowPercent)
    {
        var parts = value.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is >= 1 and <= 4 && parts.All(part => TryBoundedLength(part, minimum, maximum, allowPercent: allowPercent));
    }

    private static bool TryBoundedLength(string value, double minimum, double maximum, bool allowUnitless = false, bool allowPercent = false)
    {
        var match = LengthPattern().Match(value);
        if (!match.Success || !double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return false;
        var unit = match.Groups[2].Value;
        if (unit.Length == 0 && !allowUnitless && number != 0) return false;
        if (unit == "%" && !allowPercent) return false;
        var normalized = unit switch { "px" => number / 16d, "%" => number / 100d, _ => number };
        return normalized >= minimum && normalized <= maximum;
    }

    private static bool HasExcessiveNumber(string value, double maximum)
    {
        foreach (Match match in NumberPattern().Matches(value))
            if (double.TryParse(match.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && Math.Abs(number) > maximum) return true;
        return false;
    }

    private static bool ValidateCompiledOutput(string compiled, CustomCssValidationSummary expected)
    {
        if (HasDangerousValueToken(compiled) || compiled.Contains("@import", StringComparison.OrdinalIgnoreCase)) return false;
        var reparsed = Parser.Parse(compiled);
        var rules = new List<(IRule Rule, int Depth)>();
        CollectRules(reparsed.Children.OfType<IRule>(), 1, rules);
        var styles = rules.Select(item => item.Rule).OfType<IStyleRule>().ToList();
        return rules.Count == expected.RuleCount &&
               styles.Sum(rule => rule.Selector is ListSelector list ? list.Length : 1) == expected.SelectorCount &&
               styles.Sum(rule => rule.Style.Length) == expected.DeclarationCount &&
               styles.All(rule => SelectorStartsWithScope(rule.Selector));
    }

    private static bool SelectorStartsWithScope(ISelector selector)
    {
        var values = selector is ListSelector list ? list.Cast<ISelector>() : [selector];
        return values.All(item => item.Text.StartsWith(TenantScope + " ", StringComparison.Ordinal));
    }

    private static void AddError(CustomCssValidationResult result, string code, string message, string source, string token, string? selector = null, string? property = null)
    {
        var index = string.IsNullOrEmpty(token) ? 0 : source.IndexOf(token, StringComparison.OrdinalIgnoreCase);
        var (line, column) = Locate(source, Math.Max(index, 0));
        result.Errors.Add(new CustomCssValidationError { Code = code, Message = message, Line = line, Column = column, Selector = selector, Property = property });
    }

    private static (int Line, int Column) Locate(string source, int index)
    {
        var line = 1;
        var column = 1;
        for (var i = 0; i < index && i < source.Length; i++)
        {
            if (source[i] == '\n') { line++; column = 1; }
            else column++;
        }
        return (line, column);
    }

    private static CustomCssValidationError ErrorAt(string code, string message, int line, int column) =>
        new() { Code = code, Message = message, Line = line, Column = column };

    [GeneratedRegex(@"^(?:screen|all)?\s*(?:and\s*)?\((?:min|max)-(?:width|height):\s*(?:\d+(?:\.\d+)?)(?:px|rem|em)\)(?:\s+and\s+\((?:min|max)-(?:width|height):\s*(?:\d+(?:\.\d+)?)(?:px|rem|em)\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex MediaConditionPattern();
    [GeneratedRegex(@"^:nth-child\(\s*(?:odd|even|[+-]?\d*n(?:\s*[+-]\s*\d+)?|\d+)\s*\)$", RegexOptions.IgnoreCase)]
    private static partial Regex NthChildPattern();
    [GeneratedRegex(@"^(?:#[0-9a-f]{3,8}|[a-z]+|rgba?\([0-9.,%\s]+\)|hsla?\([0-9.,%\s]+\)|transparent|currentcolor)$", RegexOptions.IgnoreCase)]
    private static partial Regex ColorPattern();
    [GeneratedRegex(@"^(-?\d+(?:\.\d+)?)(px|rem|em|%)?$", RegexOptions.IgnoreCase)]
    private static partial Regex LengthPattern();
    [GeneratedRegex(@"^(?:none|(?:repeat\([1-6],\s*(?:1fr|minmax\(0,\s*1fr\))\)|(?:auto|\d+(?:\.\d+)?(?:fr|px|rem|em|%)|minmax\(0,\s*1fr\))(?:\s+(?:auto|\d+(?:\.\d+)?(?:fr|px|rem|em|%)|minmax\(0,\s*1fr\))){0,5}))$", RegexOptions.IgnoreCase)]
    private static partial Regex GridPattern();
    [GeneratedRegex(@"^(?:auto|span\s+[1-6]|[1-7](?:\s*/\s*(?:span\s+[1-6]|[1-7]))?)$", RegexOptions.IgnoreCase)]
    private static partial Regex GridLinePattern();
    [GeneratedRegex(@"^(?:none|(?:inset\s+)?(?:-?\d+(?:\.\d+)?(?:px|rem|em)\s+){2,4}(?:#[0-9a-f]{3,8}|rgba?\([0-9.,%\s]+\)|[a-z]+)(?:\s*,\s*(?:inset\s+)?(?:-?\d+(?:\.\d+)?(?:px|rem|em)\s+){2,4}(?:#[0-9a-f]{3,8}|rgba?\([0-9.,%\s]+\)|[a-z]+)){0,3})$", RegexOptions.IgnoreCase)]
    private static partial Regex BoxShadowPattern();
    [GeneratedRegex(@"-?\d+(?:\.\d+)?")]
    private static partial Regex NumberPattern();
}
