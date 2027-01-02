using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SLSKDONET.Tests.Architecture;

/// <summary>"Reduce motion" switches off what is in one file, so an animation written in a view would escape it.</summary>
public class MotionGuardTests
{
    private static readonly Regex Movement = new(@"<(Transitions|\w*Transition|Animation|CrossFade|PageSlide)[\s>/]", RegexOptions.Compiled);

    [Fact]
    public void Animations_LiveInMotionAxaml()
    {
        var offenders = new[] { "Views", "Themes", "src" }
            .Select(d => Path.Combine(RepoGuard.Root, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.axaml", SearchOption.AllDirectories))
            .Where(f => Path.GetFileName(f) is not ("Motion.axaml" or "SplashScreen.axaml")) // the splash shows before settings are read
            .Where(f => Movement.IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(RepoGuard.Root, f)).ToList();
        Assert.True(offenders.Count == 0, "Move these animations to Themes/Motion.axaml:\n" + string.Join("\n", offenders));
    }
}
