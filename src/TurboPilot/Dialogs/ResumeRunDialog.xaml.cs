using System.Windows;
using TurbolandTheme.Wpf.Controls;

namespace TurboPilot.Dialogs;

/// <summary>
/// What the user decided about an interrupted coordinated run.
/// </summary>
public enum ResumeRunChoice
{
	Cancel,
	Continue,
	Fresh,
}

/// <summary>
/// Asks whether an interrupted coordinated run should be continued from
/// its last passing phase or replaced by a new run from scratch. Closing
/// the dialog by Escape or its frame box answers Cancel: nothing is
/// decided until the user says so.
/// </summary>
public partial class ResumeRunDialog : TurbolandFloatingDialog
{
	public ResumeRunChoice Choice { get; private set; } = ResumeRunChoice.Cancel;

	public ResumeRunDialog()
	{
		InitializeComponent();
	}

	/// <summary>
	/// Asks <paramref name="message"/> over <paramref name="owner"/> and
	/// waits for the answer.
	/// </summary>
	public static ResumeRunChoice Ask(Window owner, string message)
	{
		var dialog = new ResumeRunDialog { Message = { Text = message } };
		dialog.ShowDialog(owner);
		return dialog.Choice;
	}

	private void OnContinue(object sender, RoutedEventArgs e)
	{
		Choice = ResumeRunChoice.Continue;
		Close(true);
	}

	private void OnFresh(object sender, RoutedEventArgs e)
	{
		Choice = ResumeRunChoice.Fresh;
		Close(true);
	}

	private void OnCancel(object sender, RoutedEventArgs e) => Close(false);
}
