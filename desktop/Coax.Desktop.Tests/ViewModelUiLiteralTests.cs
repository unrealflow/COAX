using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>
/// Phase 6 gate: the ViewModel layer never names UI framework types.
/// The literal list is enforced over every <c>.cs</c> under <c>ViewModels/</c>
/// (comments included) so the old "service abstraction allowlist" cannot drift back.
/// </summary>
public sealed class ViewModelUiLiteralTests
{
    private static readonly Regex Forbidden = new(
        @"\b(Avalonia|Dispatcher|Clipboard|MessageBox|TopLevel|Window)\b",
        RegexOptions.Compiled);

    [Fact]
    public void ViewModels_DoNotReferenceUiFrameworkTypes()
    {
        var root = FindViewModels();
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
        {
            var lineNo = 0;
            foreach (var line in File.ReadLines(file))
            {
                lineNo++;
                if (Forbidden.IsMatch(line))
                    offenders.Add($"{Path.GetFileName(file)}:{lineNo}: {line.Trim()}");
            }
        }

        Assert.Empty(offenders);
    }

    private static string FindViewModels()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "desktop", "Coax.Desktop", "ViewModels");
            if (Directory.Exists(candidate)) return candidate;
        }

        throw new DirectoryNotFoundException("desktop/Coax.Desktop/ViewModels not found");
    }
}
