using PS4Trophy.Core.Models;
using PS4Trophy.Core.Services;
using PS4Trophy.Data;
using PS4Trophy.Web;
using Xunit;

namespace PS4Trophy.Core.Tests;

public class TrophyMatchingAndWebTests
{
    [Fact]
    public void MatchTrophies_MatchesByNameAndGrade_EvenWhenOrderDiffersOrDlcMissing()
    {
        var local = new List<TrophyEntry>
        {
            new() { Id = 0, Name = "Master of All", Grade = TrophyGrade.Platinum, GroupId = -1 },
            new() { Id = 1, Name = "DLC Trophy", Grade = TrophyGrade.Bronze, GroupId = 1 },
            new() { Id = 2, Name = "Hero’s Journey", Grade = TrophyGrade.Gold, GroupId = -1 }
        };

        var remote = new List<PsnProfileTrophyRecord>
        {
            new(0, "Hero's Journey", TrophyGrade.Gold, "Base", new DateTime(2022, 4, 1, 10, 0, 0, DateTimeKind.Utc)),
            new(1, "Master of All", TrophyGrade.Platinum, "Base", new DateTime(2022, 4, 2, 15, 0, 0, DateTimeKind.Utc))
        };

        var matcher = new TrophyMatchingService();
        var matches = matcher.MatchTrophies(local, remote);

        Assert.Equal("Master of All", matches[0].Remote?.Title);
        Assert.Null(matches[1].Remote);
        Assert.Equal("Hero's Journey", matches[2].Remote?.Title);
    }

    [Fact]
    public async Task PsnProfilesParser_ParsesRealBoxHtmlStructure()
    {
        string html = """
        <html><body>
          <div class="title-bar"><h3>Batman: Arkham Knight Trophies</h3></div>
          <div class="box no-top-border">
            <span class="title">Batman: Arkham Knight</span>
            <table></table><table></table>
            <table>
              <tr class="completed">
                <td><img src="icon.png"/></td>
                <td><a class="title" href="/trophy/1">I AM the Batman!</a><br/>Reclaim your city.</td>
                <td><span class="typo-top-date"><nobr>2nd Jul 2019</nobr></span><br/><span class="typo-bottom-date"><nobr>10:17:48 PM</nobr></span></td>
                <td><img title="Platinum" src="/images/platinum.png"/></td>
              </tr>
              <tr>
                <td><img src="icon2.png"/></td>
                <td><a class="title" href="/trophy/2">Unearned Trophy</a><br/>Do something.</td>
                <td></td>
                <td><img title="Bronze" src="/images/bronze.png"/></td>
              </tr>
            </table>
          </div>
        </body></html>
        """;

        var parser = new PsnProfilesParser();
        var res = await parser.ParseHtmlAsync(html, "https://psnprofiles.com/trophies/3671-batman-arkham-knight/IlicioTester");

        Assert.True(res.Success);
        Assert.False(res.RequiresInteractiveBrowser);
        Assert.Equal("Batman: Arkham Knight", res.GameTitle);
        Assert.Equal("IlicioTester", res.PlayerName);
        Assert.Equal(2, res.Trophies.Count);
        Assert.Equal(TrophyGrade.Platinum, res.Trophies[0].Grade);
        Assert.Equal(new DateTime(2019, 7, 2, 22, 17, 48, DateTimeKind.Utc), res.Trophies[0].UnlockedAtUtc);
        Assert.Null(res.Trophies[1].UnlockedAtUtc);
    }

    [Fact]
    public async Task PsnProfilesParser_DetectsCloudflareGate()
    {
        string html = "<html><head><title>Just a moment...</title></head><body>cf-browser-verification</body></html>";
        var parser = new PsnProfilesParser();
        var res = await parser.ParseHtmlAsync(html, "https://psnprofiles.com/trophies/1-game/user");

        Assert.False(res.Success);
        Assert.True(res.RequiresInteractiveBrowser);
    }

    [Fact]
    public async Task PsnProfilesParser_ParsesTrophiesEvenWhenChallengeScriptExistsInHead()
    {
        string html = """
        <html>
          <head><script src="/cdn-cgi/challenge-platform/scripts/jsd/main.js"></script></head>
          <body>
            <div class="title-bar"><h3>Test Game Trophies</h3></div>
            <div class="box no-top-border">
              <table>
                <tr class="completed">
                  <td><img src="i.png"/></td>
                  <td><a class="title" href="/t/1">First Trophy</a></td>
                  <td><span class="typo-top-date">10 May 2024</span><span class="typo-bottom-date">12:00:00 PM</span></td>
                  <td><img title="Gold" src="/images/gold.png"/></td>
                </tr>
              </table>
            </div>
          </body>
        </html>
        """;

        var parser = new PsnProfilesParser();
        var res = await parser.ParseHtmlAsync(html, "https://psnprofiles.com/trophies/99-test-game/Tester");
        Assert.True(res.Success, res.ErrorMessage);
        Assert.Single(res.Trophies);
        Assert.Equal("First Trophy", res.Trophies[0].Title);
    }

    [Fact]
    public void MatchTrophies_CorrelatesSequentially_WhenLocalIsPortugueseAndRemoteIsEnglish()
    {
        var localPtBr = new List<TrophyEntry>
        {
            new() { Id = 0, Name = "Platina Suprema", Grade = TrophyGrade.Platinum, GroupId = -1 },
            new() { Id = 1, Name = "Primeiros Passos", Grade = TrophyGrade.Bronze, GroupId = -1 },
            new() { Id = 2, Name = "Caçador de Sombras", Grade = TrophyGrade.Silver, GroupId = -1 },
            new() { Id = 3, Name = "Mestre da Expansão", Grade = TrophyGrade.Gold, GroupId = 1 }
        };

        var remoteEn = new List<PsnProfileTrophyRecord>
        {
            new(0, "Ultimate Platinum", TrophyGrade.Platinum, "Base", new DateTime(2023, 5, 1, 20, 0, 0, DateTimeKind.Utc)),
            new(1, "First Steps", TrophyGrade.Bronze, "Base", new DateTime(2023, 5, 1, 10, 0, 0, DateTimeKind.Utc)),
            new(2, "Shadow Hunter", TrophyGrade.Silver, "Base", new DateTime(2023, 5, 1, 14, 0, 0, DateTimeKind.Utc)),
            new(3, "DLC Master", TrophyGrade.Gold, "DLC Pack 1", new DateTime(2023, 5, 2, 11, 0, 0, DateTimeKind.Utc))
        };

        var matcher = new TrophyMatchingService();
        var matches = matcher.MatchTrophies(localPtBr, remoteEn);

        Assert.Equal(4, matches.Count);
        Assert.Equal("Ultimate Platinum", matches[0].Remote?.Title);
        Assert.Equal("First Steps", matches[1].Remote?.Title);
        Assert.Equal("Shadow Hunter", matches[2].Remote?.Title);
        Assert.Equal("DLC Master", matches[3].Remote?.Title);
        Assert.All(matches, m => Assert.NotNull(m.Remote));
    }

    [Fact]
    public void FixMojibake_RepairsLegacyJsonStrings()
    {
        Assert.Equal("We’ll talk about it", PsnProfileRepository.FixMojibake("Weâ€™ll talk about it"));
    }

    [Fact]
    public async Task PsnProfilesParser_ParsesMultiDlcBoxesAndVariedDateFormats()
    {
        string html = """
        <html><body>
          <div class="title-bar"><h3>zklowii › The Witcher 3: Wild Hunt Trophies</h3></div>
          <div class="box no-top-border">
            <table><tr><td><a class="title" href="/guide">Guide Link Without Date</a></td></tr></table>
          </div>
          <div class="box no-top-border">
            <span class="title">The Witcher 3: Wild Hunt</span>
            <table class="zebra">
              <tr class="completed">
                <td><img src="p.png"/></td>
                <td><a class="title" href="/trophy/1">The Limits of the Possible</a></td>
                <td><span class="typo-top-date">14 <sup>th</sup> Sept 2024</span><br/><span class="typo-bottom-date">22:15</span></td>
                <td><img title="Platinum" src="/images/platinum.png"/></td>
              </tr>
            </table>
          </div>
          <div class="box">
            <span class="title">Hearts of Stone</span>
            <table class="zebra">
              <tr>
                <td><img src="d1.png"/></td>
                <td><a class="title" href="/trophy/2">I'm Wearing Ofri</a></td>
                <td><span class="typo-top">12th Sep, 2024</span><br/><span class="typo-bottom">9:05 PM</span></td>
                <td><img title="Bronze" src="/images/bronze.png"/></td>
              </tr>
            </table>
          </div>
          <div class="box no-top-border">
            <span class="title">Blood and Wine</span>
            <table class="zebra">
              <tr class="completed">
                <td><img src="d2.png"/></td>
                <td><a class="title" href="/trophy/3">The Witcher's Gone South</a></td>
                <td><span title="13 Sep 2024 18:30:00">Earned</span></td>
                <td><img title="Gold" src="/images/gold.png"/></td>
              </tr>
            </table>
          </div>
        </body></html>
        """;

        var parser = new PsnProfilesParser();
        var res = await parser.ParseHtmlAsync(html, "https://psnprofiles.com/trophies/3573-the-witcher-3-wild-hunt/zklowii");

        Assert.True(res.Success, res.ErrorMessage);
        Assert.Equal("The Witcher 3: Wild Hunt", res.GameTitle);
        Assert.Equal("zklowii", res.PlayerName);
        Assert.Equal(3, res.Trophies.Count(t => t.UnlockedAtUtc.HasValue));
        Assert.Contains(res.Trophies, t => t.Title == "The Limits of the Possible" && t.UnlockedAtUtc == new DateTime(2024, 9, 14, 22, 15, 0, DateTimeKind.Utc));
        Assert.Contains(res.Trophies, t => t.Title == "I'm Wearing Ofri" && t.UnlockedAtUtc == new DateTime(2024, 9, 12, 21, 5, 0, DateTimeKind.Utc));
        Assert.Contains(res.Trophies, t => t.Title == "The Witcher's Gone South" && t.UnlockedAtUtc == new DateTime(2024, 9, 13, 18, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public async Task PsnProfilesParser_And_Matcher_SkipSectionHeaderAndSidebarRows()
    {
        string html = """
        <html><body>
          <div class="title-bar"><h3>zklowii › The Witcher 3: Wild Hunt Trophies</h3></div>
          <div class="box no-top-border">
            <span class="title">Base Game</span>
            <table class="zebra">
              <tr><td><img title="Platinum" src="/platinum.png"/></td><td><a href="#base">Base Game</a></td><td></td></tr>
              <tr class="completed">
                <td><img src="p.png"/></td>
                <td><a class="title" href="/trophy/1">The Limits of the Possible</a></td>
                <td><span class="typo-top-date">17th Jul 2025</span><br/><span class="typo-bottom-date">9:05:18 AM</span></td>
                <td><img title="Platinum" src="/images/platinum.png"/></td>
              </tr>
            </table>
          </div>
          <div class="box">
            <span class="title">Hearts of Stone</span>
            <table class="zebra">
              <tr><td></td><td><span>Hearts of Stone</span></td><td></td></tr>
              <tr class="completed">
                <td><img src="d1.png"/></td>
                <td><a class="title" href="/trophy/54">I'm Not Kissing That</a></td>
                <td><span class="typo-top-date">11th Jul 2025</span><br/><span class="typo-bottom-date">1:29:10 PM</span></td>
                <td><img title="Bronze" src="/images/bronze.png"/></td>
              </tr>
            </table>
          </div>
          <div class="box">
            <table><tr><td><img title="Platinum" src="/p.png"/></td><td><a class="title" href="/Bersrqr">Bersrqr</a></td><td></td></tr></table>
          </div>
        </body></html>
        """;

        var parser = new PsnProfilesParser();
        var res = await parser.ParseHtmlAsync(html, "https://psnprofiles.com/trophies/3573-the-witcher-3-wild-hunt/Bersrqr");

        Assert.True(res.Success, res.ErrorMessage);
        Assert.Equal(2, res.Trophies.Count);
        Assert.All(res.Trophies, t => Assert.NotNull(t.UnlockedAtUtc));

        // Mesmo se registros antigos no SQLite ainda tiverem linhas de cabeçalho, o Matcher ignora essas linhas
        var local = new List<TrophyEntry>
        {
            new() { Id = 0, Name = "O limite das possibilidades", Grade = TrophyGrade.Platinum, GroupId = -1 },
            new() { Id = 1, Name = "Não vou beijar isso", Grade = TrophyGrade.Bronze, GroupId = 1 }
        };
        var pollutedRemote = new List<PsnProfileTrophyRecord>
        {
            new(0, "Base Game", TrophyGrade.Platinum, "Base Game", null),
            res.Trophies[0],
            new(2, "Hearts of Stone", null, "Hearts of Stone", null),
            res.Trophies[1],
            new(4, "Bersrqr", TrophyGrade.Platinum, "DLC 6", null)
        };
        var matches = new TrophyMatchingService().MatchTrophies(local, pollutedRemote);
        Assert.All(matches, m => Assert.NotNull(m.Remote?.UnlockedAtUtc));
    }
}
