using System.Reflection;
using System.Text.RegularExpressions;
using Citus.Business.Blazor.State;
using Citus.Ui.Shared.Patterns;
using Microsoft.AspNetCore.Components;

namespace Citus.Business.Blazor.Tests;

/// <summary>
/// A string component parameter written without "@" (Memo="_memo") is passed
/// the literal text "_memo", not the field's value — the new-invoice header
/// rendered "_customerDisplay" and "ShellState.ActiveCompany.BaseCurrencyCode"
/// this way. Non-string parameters are evaluated as C# either way, so only
/// string parameters are checked.
/// </summary>
public sealed class RazorStringParameterBindingTests
{
    private static readonly Regex ComponentTag = new(@"<([A-Z]\w*)\s", RegexOptions.Compiled);
    private static readonly Regex BareAttribute = new(@"(?<![@\w-])([A-Z]\w*)=""([^""@]*)""", RegexOptions.Compiled);
    private static readonly Regex MemberReference = new(@"^(_\w+|[A-Z]\w*(\.\w+)+)$", RegexOptions.Compiled);

    [Fact]
    public void StringParametersAreNotBoundToBareMemberNames()
    {
        var stringParameters = StringParametersByComponent(
            typeof(BusinessShellState).Assembly, typeof(CitusReportTable).Assembly);
        var srcRoot = FindSourceRoot();
        var violations = new List<string>();

        foreach (var project in new[] { "Citus.Business.Blazor", "Citus.Ui.Shared" })
        {
            foreach (var file in Directory.EnumerateFiles(Path.Combine(srcRoot, project), "*.razor", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                {
                    continue;
                }

                var text = File.ReadAllText(file);
                foreach (Match tag in ComponentTag.Matches(text))
                {
                    if (!stringParameters.TryGetValue(tag.Groups[1].Value, out var parameters))
                    {
                        continue;
                    }

                    foreach (Match attribute in BareAttribute.Matches(TagText(text, tag.Index + tag.Length - 1)))
                    {
                        var (name, value) = (attribute.Groups[1].Value, attribute.Groups[2].Value.Trim());
                        if (parameters.Contains(name) && MemberReference.IsMatch(value))
                        {
                            var line = text[..tag.Index].Count(c => c == '\n') + 1;
                            violations.Add($"{Path.GetRelativePath(srcRoot, file)}:{line} <{tag.Groups[1].Value} {name}=\"{value}\"> needs \"@{value}\"");
                        }
                    }
                }
            }
        }

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
    }

    // The attribute text of a tag, up to the closing '>' outside quotes
    // (attribute values may hold lambdas, which contain "=>").
    private static string TagText(string text, int start)
    {
        var inQuotes = false;
        for (var i = start; i < text.Length; i++)
        {
            if (text[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (text[i] == '>' && !inQuotes)
            {
                return text[start..i];
            }
        }

        return text[start..];
    }

    private static Dictionary<string, HashSet<string>> StringParametersByComponent(params Assembly[] assemblies)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var type in assemblies.SelectMany(a => a.GetTypes()).Where(t => typeof(IComponent).IsAssignableFrom(t)))
        {
            var name = type.Name.Split('`')[0];
            foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public))
            {
                if (property.PropertyType == typeof(string) && property.GetCustomAttribute<ParameterAttribute>() is not null)
                {
                    if (!result.TryGetValue(name, out var set))
                    {
                        result[name] = set = new HashSet<string>(StringComparer.Ordinal);
                    }

                    set.Add(property.Name);
                }
            }
        }

        return result;
    }

    private static string FindSourceRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Citus.Business.Blazor");
            if (Directory.Exists(candidate))
            {
                return Path.Combine(dir.FullName, "src");
            }
        }

        throw new DirectoryNotFoundException("backend/src was not found above the test output directory.");
    }
}
