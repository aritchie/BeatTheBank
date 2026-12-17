using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeatTheBank;


[ShellMap<LeaderboardPage>(registerRoute: false)]
public partial class LeaderboardViewModel(
    IMediator mediator,
    INavigator navigator,
    ILogger<LeaderboardViewModel> logger
) : ObservableObject, IPageLifecycleAware
{
    [ObservableProperty] List<PlayerStats> players = new();
    [ObservableProperty] bool isRefreshing;


    public void OnAppearing() => _ = this.RefreshAsync();
    public void OnDisappearing() { }


    [RelayCommand]
    async Task NewGame(string? playerName = null) 
    {
        if (!string.IsNullOrWhiteSpace(playerName))
        {
            await navigator.NavigateTo<GameViewModel>(vm => vm.Name = playerName);
        }
        else
        {
            await navigator.NavigateTo<GameViewModel>();
        }
    }

    [RelayCommand]
    async Task RefreshAsync()
    {
        this.IsRefreshing = true;
        try
        {
            var results = await mediator.Request(new GetLeaderboardRequest(20));
            this.Players = results.Result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load leaderboard");
        }
        finally
        {
            // otherwise a failed load leaves the pull-to-refresh spinner going forever
            this.IsRefreshing = false;
        }
    }
}
