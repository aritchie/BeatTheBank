namespace BeatTheBank;

public partial class App : Application
{
	public App()
	{
		this.InitializeComponent();
		// the vault theme is designed dark-only
		this.UserAppTheme = AppTheme.Dark;
	}

	protected override Window CreateWindow(IActivationState? activationState)
		=> new (new AppShell());
}

