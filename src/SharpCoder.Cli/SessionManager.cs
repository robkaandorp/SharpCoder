using System.Text.Json;

namespace SharpCoder.Cli;

/// <summary>
/// Foundation for automatic, managed sessions: resolves the current workdir's session from the
/// workspace registry, creates the folder layout, owns its single-writer lock, and atomically
/// maintains <c>latest.json</c> and the metadata manifest. Lifecycle commands (new, open,
/// rename and list) are implemented here; compaction checkpoints, forks and artifact tools
/// build on this class in later phases.
/// </summary>
internal sealed class SessionManager : IDisposable
{
    private readonly SharpCoderHome _home;
    private readonly CliOptions _options;
    private readonly string _cliVersion;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<DateTimeOffset> _localNow;
    private readonly string _workDirectory;
    private readonly string _workDirectoryKey;

    private ManagedSession? _active;

    public SessionManager(
        SharpCoderHome home,
        CliOptions options,
        string cliVersion,
        Func<DateTimeOffset>? utcNow = null,
        Func<DateTimeOffset>? localNow = null)
    {
        _home = home;
        _options = options;
        _cliVersion = cliVersion;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _localNow = localNow ?? (() => DateTimeOffset.Now);
        _workDirectory = Path.GetFullPath(options.WorkDirectory);
        _workDirectoryKey = WorkspacePaths.Canonicalize(_workDirectory);
    }

    /// <summary>True when registry/session files may be read and written.</summary>
    public bool HistoryEnabled => !_options.NoSessionHistory;

    /// <summary>The session loaded or created by <see cref="LoadOrCreateAsync"/>.</summary>
    public ManagedSession? Active => _active;

    /// <summary>Resumes the workdir's latest session, or creates one while preserving old files.</summary>
    public async Task<ManagedSession> LoadOrCreateAsync(CancellationToken ct = default)
    {
        if (_active is not null)
            return _active;

        if (!HistoryEnabled)
        {
            _active = ManagedSession.Ephemeral(_home, AgentSession.Create());
            return _active;
        }

        // --new deliberately skips the resume path (and --open), while --open selects a named
        // folder instead of the registry's current pointer. Both own their own registry lock.
        if (_options.NewSessionRequested)
            return await NewAsync(_options.NewSessionName, ct).ConfigureAwait(false);
        if (_options.OpenSessionName is { } openName)
            return await OpenAsync(openName, ct).ConfigureAwait(false);

        EnsureDirectories();

        // Serialize registry reads/creation and session creation across CLI processes. The active
        // process releases this short-lived registry lock and keeps only its session .lock.
        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        var (registry, registryWarning) = await LoadRegistryAsync(ct).ConfigureAwait(false);
        var warning = registryWarning;

        if (registry.Entries.TryGetValue(_workDirectoryKey, out var entry))
        {
            var (resumed, resumeWarning) = await TryLoadExistingAsync(entry.SessionName, warning, ct)
                .ConfigureAwait(false);
            if (resumed is not null)
            {
                registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
                {
                    SessionName = entry.SessionName,
                    UpdatedAt = _utcNow(),
                };
                await WriteRegistryAsync(registry, ct).ConfigureAwait(false);
                _active = resumed;
                return resumed;
            }
            warning = resumeWarning;
        }

        var created = await CreateSessionAsync(registry, explicitName: null, warning, ct)
            .ConfigureAwait(false);
        _active = created;
        return created;
    }

    /// <summary>Atomically replaces the current transcript and updates the manifest timestamp.</summary>
    public async Task SaveLatestAsync(AgentSession session, CancellationToken ct = default)
    {
        if (!HistoryEnabled || _active?.LatestPath is null || _active.Manifest is null)
            return;
        if (!string.Equals(session.SessionId, _active.Session.SessionId, StringComparison.Ordinal))
            throw new InvalidOperationException("The active managed session no longer matches the agent session.");

        await SessionFileWriter.SaveAtomicAsync(session, _active.LatestPath, ct).ConfigureAwait(false);
        _active.Manifest.UpdatedAt = _utcNow();
        await AtomicFile.WriteJsonAsync(_active.ManifestPath!, _active.Manifest, SessionJson.Options, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a fresh managed session and points this workdir at it. A live session is finalized
    /// by the caller first; its owner lock is released only after the new folder is complete.
    /// </summary>
    public async Task<ManagedSession> NewAsync(string? explicitName, CancellationToken ct = default)
    {
        RequireHistory();
        EnsureDirectories();

        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        var (registry, warning) = await LoadRegistryAsync(ct).ConfigureAwait(false);
        var created = await CreateSessionAsync(registry, explicitName, warning, ct).ConfigureAwait(false);
        ReplaceActive(created);
        return created;
    }

    /// <summary>
    /// Opens an existing managed session by name (never a file path) and makes it current for
    /// this workdir. Missing or unreadable sessions fail with an actionable error; their files
    /// are never deleted or silently replaced.
    /// </summary>
    public async Task<ManagedSession> OpenAsync(string name, CancellationToken ct = default)
    {
        RequireHistory();
        EnsureDirectories();
        var requested = SessionNaming.ValidateExplicit(name);
        var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, requested.Canonical);
        if (!Directory.Exists(directory))
        {
            throw new ArgumentException(
                $"Managed session '{requested.DisplayName}' was not found. " +
                "Use /session list to see available sessions, or --new to start one.");
        }

        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        var alreadyActive = _active is not null &&
            string.Equals(_active.Manifest?.Name, requested.Canonical, StringComparison.Ordinal);
        ManagedSession opened;
        if (alreadyActive)
        {
            // Re-opening the live session must not contend with our own owner lock.
            opened = _active!;
        }
        else
        {
            var (loaded, _) = await TryLoadExistingAsync(requested.Canonical, null, ct).ConfigureAwait(false);
            if (loaded is null)
            {
                throw new ArgumentException(
                    $"Managed session '{requested.DisplayName}' is missing or unreadable; its files were preserved. " +
                    "Use /session list to see available sessions, or --new to start one.");
            }
            opened = loaded;
        }

        try
        {
            var (registry, _) = await LoadRegistryAsync(ct).ConfigureAwait(false);
            registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
            {
                SessionName = requested.Canonical,
                UpdatedAt = _utcNow(),
            };
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);
            if (!alreadyActive)
                ReplaceActive(opened);
            return opened;
        }
        catch
        {
            if (!alreadyActive)
                opened.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Renames/moves the active session folder, updates <c>session.json</c> and every registry
    /// entry that pointed at the old name, and leaves the immutable
    /// <see cref="AgentSession.SessionId"/> and transcript untouched.
    /// </summary>
    public async Task<ManagedSessionInfo> RenameAsync(string newName, CancellationToken ct = default)
    {
        RequireHistory();
        var current = _active ?? throw new InvalidOperationException("There is no active managed session to rename.");
        if (current.Manifest is null || current.Info.Directory is null)
            throw new InvalidOperationException("The active in-memory session has no folder to rename.");

        var requested = SessionNaming.ValidateExplicit(newName);
        var oldName = current.Manifest.Name;
        var oldDisplayName = current.Manifest.DisplayName;
        var oldUpdatedAt = current.Manifest.UpdatedAt;
        var oldInfo = current.Info;
        var oldDirectory = current.Info.Directory!;
        var newDirectory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, requested.Canonical);
        if (string.Equals(requested.Canonical, oldName, StringComparison.Ordinal))
            throw new ArgumentException($"The session is already named '{oldDisplayName}'.");
        if (Directory.Exists(newDirectory))
        {
            throw new ArgumentException(
                $"Session '{requested.DisplayName}' already exists. Use /session list to choose another name.");
        }

        using var registryLock = SessionLock.Acquire(_home.Path, "workspaces.lock");
        var (registry, _) = await LoadRegistryAsync(ct).ConfigureAwait(false);
        var originalEntries = registry.Entries.ToDictionary(
            kvp => kvp.Key,
            kvp => new WorkspaceRegistryEntry
            {
                SessionName = kvp.Value.SessionName,
                UpdatedAt = kvp.Value.UpdatedAt,
            },
            WorkspacePaths.Comparer);

        var now = _utcNow();
        foreach (var key in originalEntries
                     .Where(kvp => string.Equals(kvp.Value.SessionName, oldName, StringComparison.Ordinal))
                     .Select(kvp => kvp.Key)
                     .ToArray())
        {
            registry.Entries[key] = new WorkspaceRegistryEntry
            {
                SessionName = requested.Canonical,
                UpdatedAt = now,
            };
        }

        // Windows will not move a directory while its .lock file is open, so release the owner
        // lock first and re-acquire it at the new path once the move and metadata writes succeed.
        var oldLock = current.Lock;
        oldLock?.Dispose();
        current.Lock = null;

        var moved = false;
        try
        {
            Directory.Move(oldDirectory, newDirectory);
            moved = true;
            current.Manifest.Name = requested.Canonical;
            current.Manifest.DisplayName = requested.DisplayName;
            current.Manifest.UpdatedAt = now;
            await AtomicFile.WriteJsonAsync(
                Path.Combine(newDirectory, "session.json"),
                current.Manifest,
                SessionJson.Options,
                ct).ConfigureAwait(false);
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);

            var info = current.Info with { Name = requested.DisplayName, Directory = newDirectory };
            current.Info = info;
            current.Lock = SessionLock.Acquire(newDirectory);
            return info;
        }
        catch
        {
            // Best-effort rollback: the live CLI keeps writing to a consistent old session.
            try
            {
                if (moved && Directory.Exists(newDirectory) && !Directory.Exists(oldDirectory))
                    Directory.Move(newDirectory, oldDirectory);
                // A partially acquired lock at the target would otherwise move back with the
                // folder and make the rollback re-acquire conflict with our own process token.
                var staleLock = Path.Combine(oldDirectory, ".lock");
                if (File.Exists(staleLock))
                    File.Delete(staleLock);
                current.Manifest.Name = oldName;
                current.Manifest.DisplayName = oldDisplayName;
                current.Manifest.UpdatedAt = oldUpdatedAt;
                current.Info = oldInfo;
                await AtomicFile.WriteJsonAsync(
                    Path.Combine(oldDirectory, "session.json"),
                    current.Manifest,
                    SessionJson.Options,
                    CancellationToken.None).ConfigureAwait(false);
                await WriteRegistryAsync(
                    new WorkspaceRegistry { Entries = originalEntries },
                    CancellationToken.None).ConfigureAwait(false);
                current.Lock = SessionLock.Acquire(oldDirectory);
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                // Never mask the original failure with a rollback failure.
            }
            throw;
        }
    }

    /// <summary>
    /// Lists metadata for sessions of the current workdir, or for every workdir with
    /// <paramref name="allWorkdirs"/>. Unreadable folders are skipped with a bounded warning;
    /// transcript contents are never read.
    /// </summary>
    public async Task<SessionListResult> ListAsync(bool allWorkdirs = false, CancellationToken ct = default)
    {
        RequireHistory();
        if (!Directory.Exists(_home.SessionsPath))
            return new SessionListResult(Array.Empty<SessionListEntry>(), null);

        var activeName = _active?.Manifest?.Name;
        var entries = new List<SessionListEntry>();
        var skipped = 0;
        foreach (var directory in Directory.EnumerateDirectories(_home.SessionsPath))
        {
            var name = Path.GetFileName(directory);
            if (!SessionNaming.IsValidFolderName(name, out _))
                continue; // hidden temp folders from an interrupted create are not sessions.

            try
            {
                var manifestPath = Path.Combine(directory, "session.json");
                if (!File.Exists(manifestPath))
                {
                    skipped++;
                    continue;
                }
                var json = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
                var manifest = JsonSerializer.Deserialize<SessionManifest>(json, SessionJson.Options);
                if (manifest is null || manifest.SchemaVersion != 1 ||
                    !string.Equals(manifest.Name, name, StringComparison.Ordinal))
                {
                    skipped++;
                    continue;
                }

                var rawKey = string.IsNullOrWhiteSpace(manifest.WorkDirectoryKey)
                    ? manifest.WorkDirectory
                    : manifest.WorkDirectoryKey;
                var key = string.IsNullOrWhiteSpace(rawKey) ? string.Empty : WorkspacePaths.Canonicalize(rawKey);
                var currentWorkdir = key.Length > 0 && WorkspacePaths.Comparer.Equals(key, _workDirectoryKey);
                var isActive = string.Equals(name, activeName, StringComparison.Ordinal);
                if (!allWorkdirs && !currentWorkdir && !isActive)
                    continue;

                entries.Add(new SessionListEntry(
                    Name: manifest.Name,
                    DisplayName: string.IsNullOrEmpty(manifest.DisplayName) ? manifest.Name : manifest.DisplayName,
                    Directory: directory,
                    WorkDirectory: manifest.WorkDirectory,
                    CurrentWorkdir: currentWorkdir,
                    UpdatedAt: manifest.UpdatedAt,
                    SessionId: manifest.SessionId,
                    Active: isActive));
            }
            catch (Exception ex) when (IsMetadataError(ex))
            {
                skipped++;
            }
        }

        var ordered = entries
            .OrderByDescending(entry => entry.UpdatedAt)
            .ThenBy(entry => entry.Name, StringComparer.Ordinal)
            .ToArray();
        var warning = skipped > 0
            ? $"{skipped} session folder(s) had unreadable metadata and were omitted."
            : null;
        return new SessionListResult(ordered, warning);
    }

    public void Dispose() => _active?.Dispose();

    private void RequireHistory()
    {
        if (!HistoryEnabled)
        {
            throw new InvalidOperationException(
                "Session history is disabled for this run (--no-session-history); " +
                "restart without it to use managed-session commands.");
        }
    }

    private void EnsureDirectories()
    {
        SessionPermissions.CreateDirectory(_home.Path, _home.Path);
        SessionPermissions.CreateDirectory(_home.SessionsPath, _home.Path);
    }

    private void ReplaceActive(ManagedSession replacement)
    {
        var previous = _active;
        _active = replacement;
        previous?.Dispose();
    }

    private static bool IsMetadataError(Exception ex) =>
        ex is JsonException or InvalidDataException or IOException or UnauthorizedAccessException or
            NotSupportedException or ArgumentException or InvalidOperationException or
            System.Security.SecurityException;

    private async Task<(WorkspaceRegistry Registry, string? Warning)> LoadRegistryAsync(CancellationToken ct)
    {
        if (!File.Exists(_home.RegistryPath))
            return (NewRegistry(), null);

        try
        {
            var json = await File.ReadAllTextAsync(_home.RegistryPath, ct).ConfigureAwait(false);
            var registry = JsonSerializer.Deserialize<WorkspaceRegistry>(json, SessionJson.Options)
                ?? throw new JsonException("The workspace registry is empty.");
            if (registry.SchemaVersion != 1)
                throw new InvalidDataException("Unsupported workspace registry schema version.");
            registry.Entries = NormalizeEntries(registry.Entries);
            return (registry, null);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       ArgumentException or InvalidOperationException)
        {
            var backup = PreserveCorruptRegistry();
            var suffix = backup is null ? string.Empty : "; the original was copied to a backup";
            return (NewRegistry(), $"workspace registry was unreadable{suffix}; started a new session and preserved old files.");
        }
    }

    private static WorkspaceRegistry NewRegistry() => new()
    {
        SchemaVersion = 1,
        Entries = new Dictionary<string, WorkspaceRegistryEntry>(WorkspacePaths.Comparer),
    };

    private static Dictionary<string, WorkspaceRegistryEntry> NormalizeEntries(
        Dictionary<string, WorkspaceRegistryEntry>? entries)
    {
        var normalized = new Dictionary<string, WorkspaceRegistryEntry>(WorkspacePaths.Comparer);
        if (entries is null)
            return normalized;
        foreach (var (key, value) in entries)
        {
            if (string.IsNullOrWhiteSpace(key) || value is null || string.IsNullOrWhiteSpace(value.SessionName))
                continue;
            normalized[WorkspacePaths.Canonicalize(key)] = value;
        }
        return normalized;
    }

    private string? PreserveCorruptRegistry()
    {
        var backup = $"{_home.RegistryPath}.corrupt-{_utcNow():yyyyMMddHHmmssfffffff}-{Guid.NewGuid():N}.json";
        try
        {
            File.Copy(_home.RegistryPath, backup, overwrite: false);
            SessionPermissions.SetUserOnlyFile(backup);
            return backup;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private async Task WriteRegistryAsync(WorkspaceRegistry registry, CancellationToken ct)
    {
        registry.SchemaVersion = 1;
        await AtomicFile.WriteJsonAsync(_home.RegistryPath, registry, SessionJson.Options, ct)
            .ConfigureAwait(false);
    }

    private async Task<(ManagedSession? Session, string? Warning)> TryLoadExistingAsync(
        string sessionName,
        string? priorWarning,
        CancellationToken ct)
    {
        string directory;
        try
        {
            directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, sessionName);
        }
        catch (InvalidOperationException)
        {
            return (null, AppendWarning(priorWarning,
                "the workspace registry contained an unsafe session name; started a new session."));
        }

        var latestPath = Path.Combine(directory, "latest.json");
        var manifestPath = Path.Combine(directory, "session.json");
        if (!File.Exists(latestPath) || !File.Exists(manifestPath))
            return (null, AppendWarning(priorWarning,
                "the previous session's state was missing; preserved its files and started a new session."));

        SessionLock? sessionLock = null;
        try
        {
            sessionLock = SessionLock.Acquire(directory);
            var session = await AgentSession.LoadAsync(latestPath, ct).ConfigureAwait(false);
            var manifestJson = await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false);
            var manifest = JsonSerializer.Deserialize<SessionManifest>(manifestJson, SessionJson.Options);
            if (manifest is null || manifest.SchemaVersion != 1 ||
                !string.Equals(manifest.SessionId, session.SessionId, StringComparison.Ordinal) ||
                !string.Equals(manifest.Name, sessionName, StringComparison.Ordinal) ||
                !string.Equals(manifest.Latest, "latest.json", StringComparison.OrdinalIgnoreCase))
            {
                sessionLock.Dispose();
                sessionLock = null;
                return (null, AppendWarning(priorWarning,
                    "the previous session's metadata did not match latest.json; preserved its files and started a new session."));
            }

            var info = new ManagedSessionInfo(
                Name: manifest.DisplayName.Length > 0 ? manifest.DisplayName : manifest.Name,
                Directory: directory,
                HomePath: _home.Path,
                HomeSource: _home.Source,
                HistoryEnabled: true,
                Restored: true,
                Warning: priorWarning);
            var managed = new ManagedSession
            {
                Session = session,
                Info = info,
                Manifest = manifest,
                Lock = sessionLock,
            };
            sessionLock = null;
            return (managed, priorWarning);
        }
        catch (SessionLockConflictException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or
                                       UnauthorizedAccessException or NotSupportedException or
                                       ArgumentException or InvalidOperationException)
        {
            return (null, AppendWarning(priorWarning,
                "the previous session's latest.json was unreadable; preserved its files and started a new session."));
        }
        finally
        {
            sessionLock?.Dispose();
        }
    }

    private async Task<ManagedSession> CreateSessionAsync(
        WorkspaceRegistry registry,
        string? explicitName,
        string? warning,
        CancellationToken ct)
    {
        var name = AllocateName(explicitName);
        var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, name.Canonical);
        var tempDirectory = Path.Combine(
            _home.SessionsPath,
            $".{name.Canonical}.{Guid.NewGuid():N}.tmp");

        SessionLock? sessionLock = null;
        try
        {
            SessionPermissions.CreateDirectory(tempDirectory, _home.Path);
            var latestPath = Path.Combine(tempDirectory, "latest.json");
            var contextDirectory = Path.Combine(tempDirectory, "context");
            var artifactsDirectory = Path.Combine(tempDirectory, "artifacts");
            SessionPermissions.CreateDirectory(contextDirectory, _home.Path);
            SessionPermissions.CreateDirectory(artifactsDirectory, _home.Path);

            var session = AgentSession.Create();
            var now = _utcNow();
            var manifest = new SessionManifest
            {
                Name = name.Canonical,
                DisplayName = name.DisplayName,
                SessionId = session.SessionId,
                CreatedAt = now,
                UpdatedAt = now,
                WorkDirectory = _workDirectory,
                WorkDirectoryKey = _workDirectoryKey,
                Model = _options.Model,
                CliVersion = _cliVersion,
                Latest = "latest.json",
                NextCheckpoint = 1,
                Retention = new SessionRetentionSnapshot(),
            };

            await SessionFileWriter.SaveAtomicAsync(session, latestPath, ct).ConfigureAwait(false);
            await SessionFileWriter.SaveAtomicAsync(
                session,
                Path.Combine(contextDirectory, SessionNaming.InitialSnapshotName),
                ct).ConfigureAwait(false);
            await AtomicFile.WriteJsonAsync(
                Path.Combine(tempDirectory, "session.json"),
                manifest,
                SessionJson.Options,
                ct).ConfigureAwait(false);
            await AtomicFile.WriteTextAsync(
                Path.Combine(tempDirectory, "checkpoints.jsonl"),
                string.Empty,
                ct).ConfigureAwait(false);
            await AtomicFile.WriteTextAsync(
                Path.Combine(tempDirectory, "events.jsonl"),
                string.Empty,
                ct).ConfigureAwait(false);

            // A directory move is atomic and fails if another writer won the same name race.
            Directory.Move(tempDirectory, directory);
            sessionLock = SessionLock.Acquire(directory);

            registry.Entries[_workDirectoryKey] = new WorkspaceRegistryEntry
            {
                SessionName = name.Canonical,
                UpdatedAt = now,
            };
            await WriteRegistryAsync(registry, ct).ConfigureAwait(false);

            var info = new ManagedSessionInfo(
                Name: name.DisplayName,
                Directory: directory,
                HomePath: _home.Path,
                HomeSource: _home.Source,
                HistoryEnabled: true,
                Restored: false,
                Warning: warning);
            var managed = new ManagedSession
            {
                Session = session,
                Info = info,
                Manifest = manifest,
                Lock = sessionLock,
            };
            sessionLock = null;
            return managed;
        }
        catch
        {
            sessionLock?.Dispose();
            TryDeleteTempDirectory(tempDirectory);
            throw;
        }
    }

    private SessionName AllocateName(string? explicitName)
    {
        if (explicitName is not null)
        {
            var name = SessionNaming.ValidateExplicit(explicitName);
            var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, name.Canonical);
            if (Directory.Exists(directory))
                throw new ArgumentException(
                    $"Session '{name.Canonical}' already exists. Use /session list to choose another name.");
            return name;
        }

        var baseName = SessionNaming.Generate(_localNow());
        for (var suffix = 1; suffix <= 1_000; suffix++)
        {
            var candidate = suffix == 1 ? baseName : $"{baseName}-{suffix}";
            if (!SessionNaming.IsValidFolderName(candidate, out _))
                continue;
            var directory = WorkspacePaths.GetSessionDirectory(_home.SessionsPath, candidate);
            if (!Directory.Exists(directory))
                return new SessionName(candidate, candidate);
        }
        throw new InvalidOperationException("Could not allocate an unused managed session name.");
    }

    private static void TryDeleteTempDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // A hidden temp folder is ignored by future startups and copy operations.
        }
    }

    private static string? AppendWarning(string? existing, string message) =>
        existing is null ? message : $"{existing} {message}";
}
