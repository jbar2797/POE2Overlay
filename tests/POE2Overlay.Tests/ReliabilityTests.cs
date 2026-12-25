using POE2Overlay.Core.Game;
using POE2Overlay.App;
using POE2Overlay.App.Diagnostics;
using Xunit;

namespace POE2Overlay.Tests;

public sealed class ReliabilityTests
{
    [Fact]
    public void Failing_part_is_reset_reported_once_and_does_not_stop_the_others()
    {
        var told = new List<string>(); int resets = 0, others = 0;
        var steps = new StepGuard(told.Add, () => 0);
        for (var i = 0; i < StepGuard.BrokenAfter * 3; i++)
        {
            steps.Run("Ritual", () => throw new InvalidOperationException("test"), () => resets++);
            steps.Run("Atlas", () => others++);
        }
        Assert.Equal(["Ritual"], told);
        Assert.Equal(StepGuard.BrokenAfter * 3, resets);
        Assert.Equal(StepGuard.BrokenAfter * 3, others);
    }

    [Fact]
    public void Failing_now_and_then_is_not_reported()
    {
        var told = new List<string>(); var steps = new StepGuard(told.Add, () => 0);
        for (var i = 0; i < 500; i++) { var fail = i % 2 == 0; steps.Run("Atlas", () => { if (fail) throw new InvalidOperationException("test"); }); }
        Assert.Empty(told);
    }

    [Fact]
    public void Part_that_breaks_again_after_recovering_is_told_again_but_a_flickering_one_is_not()
    {
        var told = new List<string>(); var steps = new StepGuard(told.Add, () => 0);
        void Passes(int n, bool fail) { for (var i = 0; i < n; i++) steps.Run("Atlas", () => { if (fail) throw new InvalidOperationException("test"); }); }
        Passes(StepGuard.BrokenAfter, true); Assert.Single(told);
        Passes(StepGuard.RecoveredAfter - 1, false); Passes(StepGuard.BrokenAfter, true); Assert.Single(told);
        Passes(StepGuard.RecoveredAfter, false); Passes(StepGuard.BrokenAfter, true); Assert.Equal(2, told.Count);
    }

    private static void Kill(MonsterReadCheck c, uint id, bool? flag) { c.Observe(id, flag, 5, 9); c.Observe(id, flag, 0, 9); }

    [Fact]
    public void Flag_hides_nothing_until_it_has_been_seen_working()
    {
        var c = new MonsterReadCheck();
        c.Observe(1, false, 5, 9); Assert.False(c.FlagTrusted);
        c.Observe(2, true, 5, 9); Assert.True(c.FlagTrusted);
    }

    [Fact]
    public void Flag_is_dropped_when_untargetable_monsters_keep_dying()
    {
        var c = new MonsterReadCheck(); c.Observe(1, true, 5, 9);
        for (uint i = 2; i < 2 + MonsterReadCheck.EnoughDeaths; i++) Kill(c, i, false);
        Assert.True(c.FlagBroken); Assert.False(c.FlagTrusted);
    }

    [Fact]
    public void Normal_play_with_some_spirits_raises_nothing()
    {
        var c = new MonsterReadCheck();
        for (uint i = 1; i <= 100; i++) Kill(c, i, true);
        for (uint i = 200; i < 230; i++) { Kill(c, i, false); Kill(c, i + 100, null); c.Observe(i + 200, true, 0, 0); }
        Assert.False(c.FlagBroken); Assert.False(c.HealthBroken); Assert.True(c.FlagTrusted);
    }

    [Fact]
    public void Dormant_area_is_no_false_alarm()
    {
        var c = new MonsterReadCheck();
        for (uint i = 1; i <= 100; i++) c.Observe(i, false, 9, 9);
        Assert.False(c.FlagBroken);
    }

    [Fact]
    public void Missing_health_everywhere_is_noticed_and_recovers()
    {
        var c = new MonsterReadCheck();
        for (uint i = 1; i <= MonsterReadCheck.Enough; i++) c.Observe(i, true, 0, 0);
        Assert.True(c.HealthBroken);
        c.Observe(500, true, 5, 9); Assert.False(c.HealthBroken);
    }

    private sealed class GitHub(System.Net.HttpStatusCode status, string body) : HttpMessageHandler
    {
        public string? Asked;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancel)
        {
            Asked = request.RequestUri!.ToString();
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Updates_come_only_from_our_own_repository()
    {
        var none = new GitHub(System.Net.HttpStatusCode.NotFound, "{}"); var updater = new Updater("radar.exe", "0.26.0", none);
        Assert.False(await updater.CheckAsync());   // no release yet
        Assert.Equal("https://api.github.com/repos/jbar2797/POE2Overlay/releases/latest", none.Asked);
        const string release = """{"tag_name":"v9.0.0","assets":[{"browser_download_url":"https://github.com/REPO/releases/download/v9.0.0/POE2Overlay-v9.0.0-win-x64.zip","size":1,"digest":"sha256:00"}]}""";
        foreach (var (repo, installs) in new[] { ("Polatto/POE2Radar", false), ("jbar2797/POE2Overlay", true) })
        {
            var u = new Updater("radar.exe", "0.26.0", new GitHub(System.Net.HttpStatusCode.OK, release.Replace("REPO", repo)));
            Assert.True(await u.CheckAsync());
            Assert.Equal(installs, u.CanInstall);
        }
    }

    [Fact]
    public void Local_build_never_replaces_itself()
    {
        Assert.False(Updater.IsRelease);
        Assert.False(Updater.ForThisProgram().CanInstall);
    }
}
