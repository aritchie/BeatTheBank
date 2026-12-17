using System.Globalization;

namespace BeatTheBank.Models;


public record PlayerStats
{
    public string PlayerName { get; init; } = String.Empty;
    public int GamesPlayed { get; init; }
    public int TotalWon { get; init; }
    public int PotentialWinnings { get; init; }
    public int JackpotsHit { get; init; }
    public int TimesBusted { get; init; }
    public int TimesStopped { get; init; }
    public int BestSingleGame { get; init; }
    public double AvgVaultsPerGame { get; init; }
    public double WinRate { get; init; }
    public int LongestStreak { get; init; }
    public int MoneyLeftOnTable { get; init; }
    public double RiskScore { get; init; }

    // 1-based leaderboard position - set by the leaderboard query
    public int Rank { get; init; }

    // names are stored lowercased, so present them title cased
    public string DisplayName => CultureInfo.CurrentCulture.TextInfo.ToTitleCase(this.PlayerName);

    // 0..1 for a ProgressBar
    public double RiskProgress => Math.Clamp(this.RiskScore / 100d, 0d, 1d);
}
