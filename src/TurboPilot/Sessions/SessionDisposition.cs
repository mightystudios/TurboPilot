namespace TurboPilot.Sessions;

/// <summary>
/// Determines what happens to a session's persisted history when its live
/// connection ends.
/// </summary>
public enum SessionDisposition
{
	/// <summary>
	/// Retain existing history without asking the ending model to rewrite
	/// its archive summary. Used for internal coordinated-run role resets.
	/// </summary>
	Preserve,

	/// <summary>
	/// Ask the session model for an archive label and retain the session in
	/// Past Sessions.
	/// </summary>
	SummarizeAndStore,

	/// <summary>
	/// Retain the session and its saved transcripts without asking the
	/// model for an archive label. Used when the service is unavailable or
	/// spent, so nothing can be asked of it. A resume of such a session
	/// rebuilds its context from the saved transcript rather than from a
	/// provider session.
	/// </summary>
	TranscriptOnly,

	/// <summary>
	/// Skip archive summarization and delete the session's saved history.
	/// </summary>
	Abandon,
}
