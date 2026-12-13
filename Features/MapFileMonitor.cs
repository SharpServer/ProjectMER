using System.Diagnostics;

namespace ProjectMER.Features;

// Each session owns its inbox. Late OS callbacks cannot publish to a newer session.
internal sealed class MapFileMonitor : IDisposable
{
	private readonly List<FileSystemWatcher> watchers = [];
	private readonly object gate = new();
	private readonly HashSet<string> maps = new(StringComparer.OrdinalIgnoreCase);
	private readonly HashSet<string> schematics = new(StringComparer.OrdinalIgnoreCase);
	private readonly Stopwatch quiet = new();
	private Exception? error;

	public bool HasPendingChanges
	{
		get { lock (gate) return quiet.IsRunning; }
	}

	public void Start(bool includeSchematics)
	{
		Watch(ProjectMER.MapsDir, "*.yml", false);
		if (includeSchematics)
			Watch(ProjectMER.SchematicsDir, "*.json", true);
	}

	private void Watch(string directory, string filter, bool recursive)
	{
		var watcher = new FileSystemWatcher(directory, filter)
		{
			IncludeSubdirectories = recursive,
			NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
		};
		watchers.Add(watcher);
		watcher.Changed += Changed;
		watcher.Created += Changed;
		watcher.Renamed += Changed;
		watcher.Error += (_, args) => { lock (gate) error = args.GetException(); };
		watcher.EnableRaisingEvents = true;

		void Changed(object sender, FileSystemEventArgs args)
		{
			if (string.IsNullOrEmpty(args.Name) || !args.Name.EndsWith(filter.Substring(1), StringComparison.OrdinalIgnoreCase))
				return;

			string name = recursive ? args.Name.Split(Path.DirectorySeparatorChar)[0] : Path.GetFileNameWithoutExtension(args.Name);
			if (recursive && name == args.Name)
				name = Path.GetFileNameWithoutExtension(name);
			lock (gate)
			{
				(recursive ? schematics : maps).Add(name);
				quiet.Restart();
			}
		}
	}

	public bool TryDrain(out string[] mapNames, out string[] schematicNames)
	{
		lock (gate)
		{
			if (error != null)
				throw new IOException("File watcher failed", error);

			mapNames = schematicNames = [];
			if (!quiet.IsRunning || quiet.ElapsedMilliseconds < 1000)
				return false;

			mapNames = maps.ToArray();
			schematicNames = schematics.ToArray();
			maps.Clear();
			schematics.Clear();
			quiet.Reset();
			return true;
		}
	}

	public void Dispose()
	{
		foreach (var watcher in watchers)
			watcher.Dispose();
		watchers.Clear();
	}
}
