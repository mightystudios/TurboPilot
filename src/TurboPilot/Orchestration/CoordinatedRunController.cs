using System.IO;
using System.ComponentModel;
using System.Text.Json;
using TurboPilot.Ai;
using TurboPilot.Sessions;

namespace TurboPilot.Orchestration;

internal sealed class CoordinatedRunController : IDisposable
{
	private readonly SemaphoreSlim _evaluation = new(1, 1);
	private readonly SessionStore _store;
	private SessionRecord _record;
	private readonly PhaseRunnerClient _runner;
	private readonly CancellationTokenSource _lifetime = new();
	private ChatService? _chat;
	private int _disposed;
	private int _stopping;

	internal CoordinatedRunController(
		SessionStore store,
		SessionRecord record,
		PhaseRunnerClient runner)
	{
		_store = store;
		_record = record;
		_runner = runner;
		if (record.CoordinatedRun is null)
			throw new ArgumentException("The session record is not a coordinated run.", nameof(record));
	}

	internal event Action<PhaseRunnerResponse>? StateChanged;
	internal event Action<string>? Failed;
	internal event Action? Completed;

	internal CoordinatedRunRecord Run => _record.CoordinatedRun!;

	internal void Attach(ChatService chat)
	{
		ObjectDisposedException.ThrowIf(_disposed != 0, this);
		if (_chat is not null)
			_chat.StateChanged -= OnChatStateChanged;
		if (chat.Record?.CoordinatedRun is not null)
			_record = chat.Record;
		_chat = chat;
		chat.StateChanged += OnChatStateChanged;
		_ = EvaluateAsync();
	}

	internal async Task SuspendAsync(string checkpoint)
	{
		if (Interlocked.Exchange(ref _stopping, 1) != 0)
			return;
		var chat = _chat;
		if (chat is not null)
			chat.StateChanged -= OnChatStateChanged;
		_lifetime.Cancel();
		await _evaluation.WaitAsync();
		try
		{
			Run.Status = chat is { IsWorking: true, HasPendingQuestion: false }
				? CoordinatedRunStatuses.RecoveryRequired
				: CoordinatedRunStatuses.Suspended;
			Run.Checkpoint = checkpoint;
			Run.PendingQuestion = chat?.PendingQuestionText;
			Run.PendingQuestionRole = Run.PendingQuestion is null ? null : Run.ActiveRole;
			Run.UpdatedAt = DateTimeOffset.UtcNow;
			_store.Save(_record);
		}
		finally
		{
			_evaluation.Release();
		}
	}

	internal void ClearPendingQuestion()
	{
		if (Run.PendingQuestion is null)
			return;
		Run.PendingQuestion = null;
		Run.PendingQuestionRole = null;
		Run.UpdatedAt = DateTimeOffset.UtcNow;
		_store.Save(_record);
	}

	internal void MarkRunning(PhaseRunnerResponse state)
	{
		UpdateRecord(state, state.PhaseState == "canceled"
			? CoordinatedRunStatuses.Canceled
			: state.PhaseState == "closed"
				? CoordinatedRunStatuses.Completed
				: CoordinatedRunStatuses.Running);
	}

	internal async Task CancelAsync()
	{
		if (Interlocked.Exchange(ref _stopping, 1) != 0)
			return;
		if (_chat is not null)
			_chat.StateChanged -= OnChatStateChanged;
		_lifetime.Cancel();
		await _evaluation.WaitAsync();
		try
		{
			var state = await _runner.CancelAsync(Run.StatePath);
			state = _runner.ReadState(Run.StatePath);
			UpdateRecord(state, CoordinatedRunStatuses.Canceled);
		}
		catch
		{
			Interlocked.Exchange(ref _stopping, 0);
			if (_chat is { } chat)
				chat.StateChanged += OnChatStateChanged;
			throw;
		}
		finally
		{
			_evaluation.Release();
		}
		Completed?.Invoke();
	}

	private void OnChatStateChanged()
	{
		var chat = _chat;
		if (chat is null || chat.IsWorking || chat.HasPendingQuestion)
			return;
		_ = EvaluateAsync();
	}

	private async Task EvaluateAsync()
	{
		if (_disposed != 0 || _stopping != 0)
			return;
		try
		{
			await _evaluation.WaitAsync(_lifetime.Token);
		}
		catch (OperationCanceledException)
		{
			return;
		}
		try
		{
			var chat = _chat;
			if (_stopping != 0 || chat is null || chat.IsWorking || chat.HasPendingQuestion)
				return;
			var state = _runner.ReadState(Run.StatePath);
			if (state.CancelRequested)
			{
				state = await _runner.CancelAsync(Run.StatePath, _lifetime.Token);
				state = _runner.ReadState(Run.StatePath);
				UpdateRecord(state, CoordinatedRunStatuses.Canceled);
				StateChanged?.Invoke(state);
				Completed?.Invoke();
				return;
			}
			UpdateRecord(
				state,
				state.PhaseState switch
				{
					"closed" => CoordinatedRunStatuses.Completed,
					"canceled" => CoordinatedRunStatuses.Canceled,
					_ => CoordinatedRunStatuses.Running,
				});
			StateChanged?.Invoke(state);

			PhaseRunnerResponse? transitioned = null;
			if (state.PhaseState is "completed" or "replacing"
				&& string.Equals(state.ActiveRole, "executor", StringComparison.Ordinal))
			{
				transitioned = await _runner.EnterReviewAsync(
					Run.StatePath,
					_lifetime.Token);
			}
			else if (string.Equals(state.ActiveRole, "orchestrator", StringComparison.Ordinal)
				&& File.Exists(state.DecisionPath))
			{
				transitioned = await _runner.ApplyDecisionAsync(
					Run.StatePath,
					_lifetime.Token);
			}

			if (transitioned is not null)
			{
				UpdateRecord(
					transitioned,
					transitioned.PhaseState switch
					{
						"closed" => CoordinatedRunStatuses.Completed,
						"canceled" => CoordinatedRunStatuses.Canceled,
						_ => CoordinatedRunStatuses.Running,
					});
				StateChanged?.Invoke(transitioned);
				state = transitioned;
			}
			if (state.PhaseState is "closed" or "canceled")
				Completed?.Invoke();
			else if (state.PhaseState == "failed")
				throw new InvalidOperationException(state.Progress.Message);
		}
		catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
		{
		}
		catch (Exception ex) when (ex is IOException
			or UnauthorizedAccessException
			or InvalidDataException
			or InvalidOperationException
			or Win32Exception
			or JsonException)
		{
			Run.Status = CoordinatedRunStatuses.RecoveryRequired;
			Run.Checkpoint = ex.Message;
			Run.UpdatedAt = DateTimeOffset.UtcNow;
			try { _store.Save(_record); }
			catch (Exception) { }
			Failed?.Invoke(ex.Message);
		}
		finally
		{
			_evaluation.Release();
		}
	}

	private void UpdateRecord(PhaseRunnerResponse state, string status)
	{
		Run.Status = status;
		Run.ActivePhaseId = state.ActivePhaseId;
		Run.ActiveRole = state.ActiveRole;
		Run.Checkpoint = state.Progress.Message;
		Run.UpdatedAt = DateTimeOffset.UtcNow;
		if (status == CoordinatedRunStatuses.Completed)
			_record.Summary = state.Progress.Message;
		_record.Options = Run.Profile with
		{
			Mode = state.ActiveRole == "orchestrator"
				? "phase-orchestrator.agent"
				: "phase-executor.agent",
		};
		_store.Save(_record);
	}

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) != 0)
			return;
		Interlocked.Exchange(ref _stopping, 1);
		if (_chat is not null)
			_chat.StateChanged -= OnChatStateChanged;
		_chat = null;
		_lifetime.Cancel();
		_lifetime.Dispose();
	}
}
