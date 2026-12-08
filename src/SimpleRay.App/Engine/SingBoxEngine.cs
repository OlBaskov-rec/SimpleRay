using System.IO;
using System.Text;
using SimpleRay.Core.Engine;

namespace SimpleRay.App.Engine;

public sealed class EngineOptions
{
    /// <summary>Full path to sing-box.exe.</summary>
    public required string ExecutablePath { get; init; }
    /// <summary>Optional per-config engine choice, evaluated under the lifecycle gate on every start.</summary>
    public Func<string, string>? ExecutableSelector { get; init; }

    /// <summary>Working dir where config.json is written and *.srs rule-sets live.</summary>
    public required string WorkingDirectory { get; init; }

    public string ConfigFileName { get; init; } = "config.json";

    /// <summary>
    /// Run <c>sing-box check</c> on the generated config before starting, so a config
    /// error surfaces as a real diagnostic instead of the opaque "exited immediately".
    /// </summary>
    public bool ValidateBeforeStart { get; init; } = true;

    /// <summary>
    /// Optional graceful terminator. When set, <see cref="SingBoxEngine.StopAsync"/> asks it
    /// to stop the process cleanly (so sing-box can tear down the TUN adapter and routes)
    /// before falling back to a hard kill.
    /// </summary>
    public IProcessTerminator? Terminator { get; init; }

    /// <summary>How long to wait for a graceful stop before hard-killing.</summary>
    public TimeSpan GracefulStopTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to let the process run before checking it didn't fail fast (bad config, no admin).</summary>
    public TimeSpan StartupProbeDelay { get; init; } = TimeSpan.FromSeconds(0.7);

    /// <summary>Creates the child process; defaults to real processes. Substituted in tests.</summary>
    public IProcessLauncher? ProcessLauncher { get; init; }
}

/// <summary>
/// Strategy for stopping the child process cleanly (e.g. sending CTRL+C on Windows).
/// Implementations must never throw — returning false lets the caller hard-kill instead.
/// </summary>
public interface IProcessTerminator
{
    /// <summary>Attempt a graceful stop. Returns true only if the process exited within <paramref name="timeout"/>.</summary>
    Task<bool> TryGracefulStopAsync(IEngineProcess process, TimeSpan timeout);
}

/// <summary>
/// Windows <see cref="IVpnEngine"/>: owns the sing-box child process — writes the
/// generated config, starts/stops the process and surfaces its logs and state.
/// No control port is opened — the process is driven purely via config file and OS
/// process signals, preserving the no-loopback-proxy invariant.
///
/// The process is created through an <see cref="IProcessLauncher"/> so the start/stop/
/// fault state machine can be tested without launching a real sing-box.
/// </summary>
public sealed class SingBoxEngine : IVpnEngine
{
    private readonly EngineOptions _options;
    private string _executablePath;
    private readonly IProcessLauncher _launcher;
    private readonly object _gate = new();
    private IEngineProcess? _process;

    // Serializes the whole start/stop lifecycle so no two StartAsync (e.g. the watchdog's direct
    // restart racing a manual connect) run concurrently and the check-and-set of State is atomic.
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);

    public SingBoxEngine(EngineOptions options)
    {
        _options = options;
        _executablePath = options.ExecutablePath;
        _launcher = options.ProcessLauncher ?? new SystemProcessLauncher();
    }

    public EngineState State { get; private set; } = EngineState.Stopped;

    public event EventHandler<EngineState>? StateChanged;
    public event EventHandler<string>? LogReceived;

    public string ConfigPath => Path.Combine(_options.WorkingDirectory, _options.ConfigFileName);

    public async Task StartAsync(string configJson, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State is EngineState.Running or EngineState.Starting)
                throw new InvalidOperationException("Engine already running.");
            _executablePath = _options.ExecutableSelector?.Invoke(configJson) ?? _options.ExecutablePath;
            EnsureFilesExist();

            WriteConfig(configJson);

            // Pre-flight validation, before we enter Starting or spawn the tunnel: a bad
            // config throws here with the checker's own message, so the caller shows a real
            // reason instead of the later "exited immediately (code 1)".
            if (_options.ValidateBeforeStart)
                await ValidateConfigAsync(ct).ConfigureAwait(false);

            SetState(EngineState.Starting);

            var process = _launcher.Create(
                _executablePath,
                $"run -c \"{ConfigPath}\" -D \"{_options.WorkingDirectory}\"",
                _options.WorkingDirectory);
            process.OutputReceived += line => LogReceived?.Invoke(this, line);

            lock (_gate)
            {
                _process = process;
            }

            try
            {
                if (!process.Start())
                    throw new InvalidOperationException("Failed to start sing-box.");
            }
            catch
            {
                ClearProcess(process);
                SetState(EngineState.Faulted);
                throw;
            }

            // Give the process a moment to fail fast (bad config, no admin for TUN).
            try
            {
                await Task.Delay(_options.StartupProbeDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await StopCoreAsync().ConfigureAwait(false); // teardown must NOT be cancellable
                throw;
            }

            lock (_gate)
            {
                // Subscribe before probing; the handler shares this gate with Running publication.
                // During startup it leaves disposal to this path so ExitCode remains readable.
                process.Exited += OnProcessExited;
                bool hasExited = process.HasExited;
                if (ReferenceEquals(_process, process) && !hasExited && State == EngineState.Starting)
                {
                    SetState(EngineState.Running);
                }
                else
                {
                    int code = process.ExitCode;
                    ClearProcess(process);
                    SetState(EngineState.Faulted);
                    throw new InvalidOperationException(
                        $"sing-box exited immediately (code {code}). Check logs / admin rights for TUN.");
                }
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>Runs <c>sing-box check</c>; returns (ok, combined output). No side effects.</summary>
    public async Task<(bool ok, string output)> CheckConfigAsync(string configJson, CancellationToken ct = default)
    {
        await _lifecycleGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (State is EngineState.Running or EngineState.Starting or EngineState.Stopping)
                throw new InvalidOperationException("Cannot check a config while the engine is active.");
            _executablePath = _options.ExecutableSelector?.Invoke(configJson) ?? _options.ExecutablePath;
            EnsureFilesExist();
            WriteConfig(configJson);
            var (exit, output) = await RunOnceAsync(
                $"check -c \"{ConfigPath}\" -D \"{_options.WorkingDirectory}\"", ct).ConfigureAwait(false);
            return (exit == 0, output);
        }
        finally { _lifecycleGate.Release(); }
    }

    /// <summary>Validates the already-written config; throws with diagnostics if invalid.</summary>
    private async Task ValidateConfigAsync(CancellationToken ct)
    {
        var (exit, output) = await RunOnceAsync(
            $"check -c \"{ConfigPath}\" -D \"{_options.WorkingDirectory}\"", ct).ConfigureAwait(false);
        if (exit == 0)
            return;

        // The config holds secrets; don't leave the rejected one on disk.
        TryDeleteConfig();
        // Full checker output to the log, a concise reason on the exception (which the UI shows).
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            LogReceived?.Invoke(this, line.TrimEnd());
        throw new InvalidOperationException("Invalid configuration: " + ExtractReason(output));
    }

    /// <summary>Picks the most telling line of a checker failure for a one-line message.</summary>
    private static string ExtractReason(string output)
    {
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (lines.Length == 0)
            return "sing-box check failed.";
        var flagged = lines.LastOrDefault(l =>
            l.Contains("FATAL", StringComparison.OrdinalIgnoreCase) ||
            l.Contains("ERROR", StringComparison.OrdinalIgnoreCase));
        return flagged ?? lines[^1];
    }

    /// <summary>Runs sing-box once to completion, capturing stdout+stderr combined.</summary>
    private async Task<(int exitCode, string output)> RunOnceAsync(string arguments, CancellationToken ct)
    {
        using var process = _launcher.Create(_executablePath, arguments, _options.WorkingDirectory);
        var sb = new StringBuilder();
        // Output callbacks may fire on different threads — serialize appends.
        process.OutputReceived += data => { lock (sb) sb.AppendLine(data); };

        if (!process.Start())
            return (-1, "Failed to start sing-box.");
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch { /* best-effort teardown */ }
            try
            {
                await process.WaitForExitAsync(CancellationToken.None)
                    .WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch { /* preserve cancellation even if teardown fails or times out */ }
            throw;
        }
        lock (sb) return (process.ExitCode, sb.ToString());
    }

    public async Task StopAsync()
    {
        await _lifecycleGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    /// <summary>
    /// Stops the process without touching the lifecycle gate. Callers already holding the gate
    /// (the StartAsync cancellation path) use this to avoid a self-deadlock.
    /// </summary>
    private async Task StopCoreAsync()
    {
        IEngineProcess? process;
        lock (_gate)
        {
            process = _process;
            _process = null;
        }
        if (process is null)
        {
            SetState(EngineState.Stopped);
            return;
        }

        SetState(EngineState.Stopping);
        process.Exited -= OnProcessExited;
        try
        {
            // 1) Try a graceful stop so sing-box removes the TUN adapter/routes itself.
            bool exited = false;
            if (_options.Terminator is { } terminator && !process.HasExited)
            {
                try
                {
                    exited = await terminator.TryGracefulStopAsync(process, _options.GracefulStopTimeout)
                        .ConfigureAwait(false);
                }
                catch
                {
                    exited = false; // never let a terminator failure block shutdown
                }
            }

            // 2) Hard-kill fallback if it didn't exit cleanly.
            if (!process.HasExited && !exited)
            {
                process.Kill();
                await process.WaitForExitAsync().ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException) { /* already gone */ }
        finally
        {
            process.Dispose();
            TryDeleteConfig(); // the generated config holds secrets — don't leave it on disk
            SetState(EngineState.Stopped);
        }
    }

    private void TryDeleteConfig()
    {
        try
        {
            if (File.Exists(ConfigPath))
                File.Delete(ConfigPath);
        }
        catch { /* best-effort cleanup */ }
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        // Fault only when the process that exited is the one we currently own. A stale exit
        // (from a process already replaced or stopped) must not flip a fresh state to Faulted.
        lock (_gate)
        {
            if (sender is not IEngineProcess p || !ReferenceEquals(_process, p))
                return;

            // StartAsync still needs ExitCode for its fail-fast diagnostic and owns disposal.
            if (State != EngineState.Starting)
                ClearProcess(p);
            SetState(EngineState.Faulted);
        }
    }

    /// <summary>Detaches, clears and disposes the process; returns true if it was the current one.</summary>
    private bool ClearProcess(IEngineProcess process)
    {
        bool wasCurrent;
        lock (_gate)
        {
            wasCurrent = ReferenceEquals(_process, process);
            if (wasCurrent)
                _process = null;
        }
        try { process.Exited -= OnProcessExited; } catch { /* ignore */ }
        try { process.Dispose(); } catch { /* ignore */ }
        return wasCurrent;
    }

    private void WriteConfig(string configJson)
    {
        Directory.CreateDirectory(_options.WorkingDirectory);
        File.WriteAllText(ConfigPath, configJson, new UTF8Encoding(false));
    }

    private void EnsureFilesExist()
    {
        if (!File.Exists(_executablePath))
            throw new FileNotFoundException("VPN engine executable not found.", _executablePath);
    }

    private void SetState(EngineState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(this, state);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }
}
