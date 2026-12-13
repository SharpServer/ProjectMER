using System.Diagnostics;
using MEC;
using ProjectMER.Features.Serializable;

namespace ProjectMER.Features;

internal sealed class MapReloadService
{
	private readonly Dictionary<string, MapSchematic> automatic = [];
	private readonly Dictionary<string, MapSchematic> manual = [];
	private readonly Stopwatch elapsed = new();
	private TimeSpan? duration;
	private MapFileMonitor? monitor;
	private CoroutineHandle worker;
	private Queue<string> remaining = new();
	private Task<MapUtils.SchematicDataLoadResult>? validation;
	private MapSchematic? candidate;
	private string? validatingName;

	public string Status => "File watch: " + (monitor == null ? "off" : duration is TimeSpan limit
		? $"on (YML + JSON, {Math.Max(0, Math.Ceiling((limit - elapsed.Elapsed).TotalSeconds))}s remaining)"
		: "on (configured YML only)") + $". Pending: {automatic.Count} automatic, {manual.Count} manual.";

	public void Start(bool configured)
	{
		if (configured)
			StartWatching(null);
		worker = Timing.RunCoroutine(Process());
	}

	public bool StartWatching(int? minutes)
	{
		var next = new MapFileMonitor();
		try
		{
			next.Start(minutes.HasValue);
		}
		catch (Exception e)
		{
			next.Dispose();
			Logger.Error(e);
			return false;
		}

		StopWatching();
		monitor = next;
		duration = minutes.HasValue ? TimeSpan.FromMinutes(minutes.Value) : null;
		elapsed.Restart();
		return true;
	}

	public void StopWatching()
	{
		monitor?.Dispose();
		monitor = null;
		automatic.Clear();
		if (manual.Count == 0)
			ResetValidation();
	}

	public void ResetRound()
	{
		bool configured = monitor != null && duration == null;
		StopWatching();
		manual.Clear();
		ResetValidation();
		if (configured)
			StartWatching(null);
		if (!worker.IsRunning)
			worker = Timing.RunCoroutine(Process());
	}

	public void Stop()
	{
		StopWatching();
		manual.Clear();
		ResetValidation();
		if (worker.IsRunning)
			Timing.KillCoroutines(worker);
	}

	public bool QueueAll(out string response)
	{
		if (manual.Count != 0 || MapUtils.IsAnyStaggeredLoadInProgress)
		{
			response = "Map loading is already in progress. Try again when it finishes.";
			return false;
		}

		foreach (var pair in MapUtils.LoadedMaps)
		{
			if (pair.Key != MapUtils.UntitledMapName && !pair.Value.IsDirty)
				manual.Add(pair.Key, pair.Value);
		}

		automatic.Clear();
		ResetValidation();
		if (manual.Count > 0)
			MapUtils.ClearSchematicDataCache();
		response = $"Queued {manual.Count} maps. Skipped {MapUtils.LoadedMaps.Count - manual.Count} unsaved/Untitled. Check server log for failures.";
		return manual.Count > 0;
	}

	private IEnumerator<float> Process()
	{
		while (true)
		{
			yield return validation == null ? Timing.WaitForSeconds(0.2f) : Timing.WaitForOneFrame;
			try
			{
				PollFiles();
				if (monitor?.HasPendingChanges != true && !MapUtils.IsAnyStaggeredLoadInProgress)
					ProcessNext();
			}
			catch (Exception e)
			{
				Logger.Error(e);
				ResetValidation();
			}
		}
	}

	private void PollFiles()
	{
		if (monitor == null)
			return;
		if (duration.HasValue && elapsed.Elapsed >= duration.Value)
		{
			StopWatching();
			return;
		}

		string[] maps, schematics;
		try
		{
			if (!monitor.TryDrain(out maps, out schematics))
				return;
		}
		catch (IOException)
		{
			StopWatching();
			throw;
		}

		foreach (var pair in MapUtils.LoadedMaps)
		{
			if (pair.Key == MapUtils.UntitledMapName)
				continue;
			if (!maps.Contains(pair.Key, StringComparer.OrdinalIgnoreCase) &&
			    (schematics.Length == 0 || !pair.Value.Schematics.Values.Any(s => schematics.Contains(s.SchematicName, StringComparer.OrdinalIgnoreCase))))
				continue;
			if (validatingName == pair.Key)
				ResetValidation();
			if (!manual.ContainsKey(pair.Key))
				automatic[pair.Key] = pair.Value;
		}
	}

	private void ProcessNext()
	{
		var queue = manual.Count > 0 ? manual : automatic;
		if (queue.Count == 0)
			return;

		string name = validatingName ?? queue.Keys.First();
		try
		{
			if (!MapUtils.LoadedMaps.TryGetValue(name, out var current) || current != queue[name] || current.IsDirty)
			{
				Logger.Warn($"Skipping reload of {name}: changed, unloaded or unsaved.");
			}
			else
			{
				if (candidate == null)
				{
					candidate = MapUtils.GetMapData(name);
					validatingName = name;
					remaining = new Queue<string>(candidate.Schematics.Values.Select(s => s.SchematicName).Distinct());
				}

				// Keep the live map until all direct JSON references have parsed successfully.
				while (remaining.Count > 0)
				{
					string schematic = remaining.Peek();
					validation ??= MapUtils.LoadSchematicDataForStaggeredAsync(schematic);
					if (!validation.IsCompleted)
						return;

					var result = validation.GetAwaiter().GetResult();
					if (result.Data?.Blocks == null)
						throw new InvalidDataException($"Cannot load schematic {schematic}", result.Error);
					remaining.Dequeue();
					validation = null;
				}

				Logger.Info($"Reloading map {name}.");
				MapUtils.LoadMapStaggered(name, candidate, MapUtils.DefaultLoadFrameBudgetMs);
			}
		}
		catch (Exception e)
		{
			Logger.Error($"Reload of {name} failed: {e}");
		}

		queue.Remove(name);
		ResetValidation();
	}

	private void ResetValidation()
	{
		validation = null;
		candidate = null;
		validatingName = null;
		remaining.Clear();
	}
}
