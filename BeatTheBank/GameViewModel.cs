using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Shiny.Speech;

namespace BeatTheBank;

[ShellMap<GamePage>]
public partial class GameViewModel(
    ILogger<GameViewModel> logger,
    INavigator navigator,
    IDialogs dialogs,
    ISpeechToTextService stt,
    ITextToSpeechService tts,
    IDeviceDisplay deviceDisplay,
    SoundEffectService sounds,
    IMediator mediator
) : ObservableObject, IPageLifecycleAware
{
    // Careful: the recognizer hears our own narration, so nothing we say aloud may contain a
    // word from SpeechKeywords or the game will trigger its own commands
    static readonly string[] NextVaultStatements = [
        "Alright, let's open it up",
        "Taking a chance and going for it",
        "Let's see what's inside this one",
        "Let's do this",
        "Come on big money!"
    ];

    readonly Random randomizer = new();
    [ObservableProperty] int rounds = 0;
    [ObservableProperty] bool isJackpot = false;


    void NotifyExecuteChanged()
    {
        this.StartOverCommand.NotifyCanExecuteChanged();
        this.ContinueCommand.NotifyCanExecuteChanged();
        this.StopCommand.NotifyCanExecuteChanged();
        this.CancelGameCommand.NotifyCanExecuteChanged();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        this.NotifyExecuteChanged();

        if (e.PropertyName is nameof(this.Status) or nameof(this.Vault) or nameof(this.WinAmount) or nameof(this.StopVault))
            base.OnPropertyChanged(new PropertyChangedEventArgs(nameof(this.StatusMessage)));
    }


    public string StatusMessage => this.Status switch
    {
        PlayState.Win => "JACKPOT! You cracked the bank",
        PlayState.Lose => "BUSTED! The alarm tripped",
        PlayState.WinStop => $"Banked ${this.WinAmount:N0} at vault {this.StopVault}",
        _ when this.Vault == 0 => "Enter your name and start cracking",
        _ => "Keep going or stop?"
    };

    public void OnAppearing()
    {
        deviceDisplay.KeepScreenOn = true;
        this.NotifyExecuteChanged();
    }
    
    [ObservableProperty] string speechText = ENABLE;
    [ObservableProperty] bool isListening;
    [ObservableProperty] string name = String.Empty;
    [ObservableProperty] int vault;
    [ObservableProperty] int stopVault;
    [ObservableProperty] int winAmount;
    [ObservableProperty] int amount;
    [ObservableProperty] PlayState status;


    [RelayCommand(CanExecute = nameof(CanStartOver))]
    async Task StartOver()
    {
        if (this.Vault > 0)
        {
            var confirm = await dialogs.Confirm(
                "Start Over",
                "Are you sure you want to start a new game?"
            );
            if (!confirm)
                return;
        }

        // a stopped game may still be revealing the remaining vaults - don't let it bleed into this one
        this.CancelReveal();

        this.Status = PlayState.InProgress;
        this.Vault = 0;
        this.Amount = 0;
        this.WinAmount = 0;
        this.StopVault = 0;
        this.Rounds = this.randomizer.Next(4, 15);
        this.IsJackpot = this.randomizer.Next(40) == 0; // 1 in 40 chance
        
        logger.LogDebug($"Rounds: {this.Rounds} - Jackpot: {this.IsJackpot}");
        
        sounds.PlayBackgroundMusic();
        await this.NextRound($"Good Luck {this.Name}.  Let's play!");
    }
    bool CanStartOver() => !String.IsNullOrWhiteSpace(this.Name);

    [RelayCommand(CanExecute = nameof(CanContinue))]
    Task Continue() => this.NextRound(null);
    bool CanContinue() => this.Vault < this.Rounds && this.Status == PlayState.InProgress && !this.stopping;

    const string ENABLE = "Voice commands off";
    const string DISABLE = "Listening for your call";

    static readonly string[] SpeechKeywords = ["yes", "next", "keep going", "continue", "go", "no", "stop", "cancel", "quit", "try again", "start over", "restart"];

    // Longest phrases first so "keep going" wins over "go" and "start over" over "stop" style overlaps
    static readonly Regex KeywordPattern = new(
        @"\b(" + String.Join("|", SpeechKeywords.OrderByDescending(x => x.Length).Select(Regex.Escape)) + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    bool listening;
    int segmentKeywordsHandled;

    [RelayCommand]
    async Task Speech()
    {
        try
        {
            if (this.listening)
            {
                await this.StopListening();
                return;
            }

            var access = await stt.RequestAccess();
            if (access != AccessState.Available)
            {
                await dialogs.Alert("Speech", "Permission denied");
                return;
            }

            this.listening = true;
            this.segmentKeywordsHandled = 0;
            stt.ResultReceived += this.OnSpeechResult;
            stt.Error += this.OnSpeechError;
            this.SpeechText = DISABLE;
            this.IsListening = true;

            await this.StartRecognizer();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "There is an issue with speech recognition");
            await this.StopListening();
            await dialogs.Alert("Error", "Something is wrong with speech recognition");
        }
    }


    // One recognition session is held open for the whole game - the platform recognizers re-arm
    // themselves internally (and recover from transient errors on their own).  Tearing the session
    // down on every error and restarting it throws away whatever the player says while the mic is
    // being rebuilt, which is exactly when they are answering
    Task StartRecognizer()
    {
        if (stt.IsListening)
            return Task.CompletedTask;

        return stt.Start(new SpeechRecognitionOptions
        {
            Culture = CultureInfo.GetCultureInfo("en-US"),
            PreferOnDevice = true,
            SilenceTimeout = TimeSpan.FromSeconds(1)
        });
    }


    async Task StopListening()
    {
        if (!this.listening)
            return;

        this.listening = false;
        stt.ResultReceived -= this.OnSpeechResult;
        stt.Error -= this.OnSpeechError;
        this.SpeechText = ENABLE;
        this.IsListening = false;

        try
        {
            await stt.Stop();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to stop speech recognition");
        }
    }


    // Keywords are matched against partial results too - KeywordHeard only fires on a FINAL
    // result, and a final result needs a stretch of silence that the game music & narration
    // rarely leave.  Partial transcripts grow as the segment goes on, so only act on keyword
    // occurrences beyond the ones already handled in this segment
    void OnSpeechResult(object? sender, SpeechRecognitionResult result)
    {
        var matches = KeywordPattern.Matches(result.Text ?? String.Empty);
        if (matches.Count > this.segmentKeywordsHandled)
        {
            var keyword = matches[^1].Value;
            this.segmentKeywordsHandled = matches.Count;
            MainThread.BeginInvokeOnMainThread(() => this.HandleKeyword(keyword));
        }

        if (result.IsFinal)
            this.segmentKeywordsHandled = 0;
    }


    void OnSpeechError(object? sender, SpeechRecognitionError error)
    {
        logger.LogWarning(error.Exception, "Speech recognition error: {Error}", error.Message);

        // the recognizer retries on its own and only stops itself after repeated failures -
        // if it has given up, bring it back so we don't go deaf while the button says we're listening
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (this.listening && !stt.IsListening)
            {
                try
                {
                    this.segmentKeywordsHandled = 0;
                    await this.StartRecognizer();
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Failed to restart speech recognition");
                }
            }
        });
    }


    void HandleKeyword(string keyword)
    {
        var txt = keyword.ToLowerInvariant();
        logger.LogInformation("Speech Result: {txt}", txt);

        switch (txt)
        {
            case "yes":
            case "next":
            case "keep going":
            case "continue":
            case "go":
                if (this.ContinueCommand.CanExecute(null))
                    this.ContinueCommand.Execute(null);
                break;

            case "no":
            case "stop":
                if (this.StopCommand.CanExecute(null))
                    this.StopCommand.Execute(null);
                break;

            case "cancel":
            case "quit":
                if (this.CancelGameCommand.CanExecute(null))
                    this.CancelGameCommand.Execute(null);
                break;

            case "try again":
            case "start over":
            case "restart":
                if (this.StartOverCommand.CanExecute(null))
                    this.StartOverCommand.Execute(null);
                break;
        }
    }

    public void OnDisappearing()
    {
        this.CancelReveal();
        sounds.StopBackgroundMusic();
        _ = this.StopListening();
    }

    
    CancellationTokenSource? revealCts;
    bool stopping;
    bool roundInProgress;

    void CancelReveal() => Interlocked.Exchange(ref this.revealCts, null)?.Cancel();


    [RelayCommand(CanExecute = nameof(CanStop))]
    async Task Stop()
    {
        this.stopping = true;
        sounds.StopBackgroundMusic();
        this.Status = PlayState.WinStop;
        this.WinAmount = this.Amount;
        this.StopVault = this.Vault;

        var cts = new CancellationTokenSource();
        this.revealCts = cts;
        var completed = false;

        try
        {
            await this.SpeakIterations(
                500,
                $"Good Job {this.Name}",
                $"You won {this.Amount} dollars",
                "Let's see what you could have won"
            );

            while (!cts.IsCancellationRequested && await this.TryNextRound())
                await Task.Delay(500, cts.Token);

            completed = !cts.IsCancellationRequested;
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Interlocked.CompareExchange(ref this.revealCts, null, cts);
            this.stopping = false;
            this.NotifyExecuteChanged();
        }

        // Saved after the reveal so PotentialAmount (this.Amount) reflects what the full game
        // would have paid - a reveal cut short by a restart already wiped the game state
        if (completed)
            await this.SaveGameResult();
    }
    bool CanStop() => this.Vault > 0 && this.Status == PlayState.InProgress && !this.roundInProgress;

    
    [RelayCommand(CanExecute = nameof(CanCancelGame))]
    async Task CancelGame()
    {
        var confirm = await dialogs.Confirm(
            "Cancel Game",
            "Are you sure you want to cancel the game and return to the leaderboard?"
        );
        if (confirm)
        {
            sounds.StopBackgroundMusic();
            await navigator.GoBack();
        }
    }
    bool CanCancelGame() => this.Status == PlayState.InProgress && this.Vault > 0;

    [RelayCommand]
    async Task ReturnToLeaderboard()
    {
        // If game is in progress, ask for confirmation
        if (this.Status == PlayState.InProgress && this.Vault > 0)
        {
            var confirm = await dialogs.Confirm(
                "Return to Leaderboard",
                "A game is in progress. Are you sure you want to return to the leaderboard and cancel this game?"
            );
            if (!confirm)
                return;
        }

        sounds.StopBackgroundMusic();
        await navigator.GoBack();
    }

    [RelayCommand]
    async Task Peek()
    {
        var message = $"Rounds: {this.Rounds}\nJackpot: {this.IsJackpot}";
        await dialogs.Alert("The Spoiler", message);
    }

    [RelayCommand]
    void PlaySound(string sound)
    {
        if (sound == "lose")
            sounds.PlayAlarm();
        else
            sounds.PlayJackpot();
    }

    
    async Task NextRound(string? greeting)
    {
        // Stop must not run while a vault is being opened (and vice versa) or both would
        // advance the vault at the same time
        this.roundInProgress = true;
        this.NotifyExecuteChanged();
        var hasNext = false;
        try
        {
            if (greeting != null)
                await this.SpeakIterations(1000, greeting);

            var index = this.randomizer.Next(0, NextVaultStatements.Length);
            var announce = NextVaultStatements[index];
            await this.SpeakIterations(1000, announce);
            hasNext = await this.TryNextRound();
        }
        finally
        {
            this.roundInProgress = false;
            this.NotifyExecuteChanged();
        }

        // the player can answer over this prompt
        if (hasNext && this.Status == PlayState.InProgress)
            await tts.SpeakAsync("What's your call?");
    }


    async Task<bool> TryNextRound()
    {
        var next = false;
        this.Vault++;

        if (this.Vault == this.Rounds)
        {
            if (this.IsJackpot)
            {
                if (this.Status != PlayState.WinStop)
                {
                    this.Status = PlayState.Win;
                    this.WinAmount = 1000000;
                    sounds.StopBackgroundMusic();
                    await this.SaveGameResult();
                }
                sounds.PlayJackpot();
            }
            else
            {
                if (this.Status != PlayState.WinStop)
                {
                    this.WinAmount = 0;
                    this.Status = PlayState.Lose;
                    sounds.StopBackgroundMusic();
                    await this.SaveGameResult();
                }
                await this.SpeakIterations(500, $"Vault {this.Vault}");
                sounds.PlayAlarm();
            }
        }
        else
        {
            if (this.Status != PlayState.WinStop)
                this.Status = PlayState.InProgress;

            this.Amount += this.GetNextAmount();
            await this.SpeakIterations(
                500,
                $"Vault {this.Vault}",
                $"{this.Amount} dollars"
            );
            next = true;
        }
        return next;
    }


    List<int>? amounts;
    int GetNextAmount()
    {
        if (this.amounts == null)
        {
            this.amounts = new();
            this.amounts.AddRange(Enumerable.Repeat(50, 10));
            this.amounts.AddRange(Enumerable.Repeat(100, 25));
            this.amounts.AddRange(Enumerable.Repeat(200, 25));
            this.amounts.AddRange(Enumerable.Repeat(250, 25));
            this.amounts.AddRange(Enumerable.Repeat(300, 25));
            this.amounts.AddRange(Enumerable.Repeat(500, 25));
            this.amounts.AddRange(Enumerable.Repeat(1000, 25));
        }
        var index = this.randomizer.Next(0, this.amounts.Count);
        var amount = this.amounts[index];
        return amount;
    }


    async Task SpeakIterations(int pauseBetween, params IEnumerable<string> sentences)
    {
        foreach (var s in sentences)
        {
            await tts.SpeakAsync(s);
            await Task.Delay(pauseBetween);
        }
    }


    Task SaveGameResult() => mediator.Send(new SaveGameResultCommand(
        this.Name,
        this.Status,
        this.WinAmount,
        this.Amount,
        this.Vault,
        this.Rounds,
        this.StopVault,
        this.IsJackpot
    ));
}


public enum PlayState
{
    InProgress,
    Win,
    WinStop,
    Lose
}