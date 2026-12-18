using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using lively.Ipc;
using lively.Models;
using Newtonsoft.Json;

namespace lively.Services
{
    /// <summary>
    /// The UI's copy of the core's settings, shared by the pages. Every write goes through <see cref="UpdateAsync"/>, one
    /// at a time: read the settings, change them, write them back, so that two pages changing different settings do
    /// not undo each other. Follows the core's SettingsChanged signal, so changes made by other clients show.
    /// </summary>
    /// <remarks>
    /// Used on the UI thread only; core events are brought there through <c>post</c>.
    /// <para>
    /// Echoes: a signal that arrives while this store reads or writes, or within <see cref="DefaultEchoWindow"/> after,
    /// is not applied, as it may be older than what was just written (signals and call replies reach the UI thread
    /// on different paths). The echo of the last write is dropped; any other such signal makes the store read the
    /// settings again once the window is over.
    /// </para>
    /// <para>
    /// Writes that wait or run are pending: <see cref="Intended"/> has their changes before the core confirms them, and
    /// <see cref="WaitForWritesAsync"/> waits for them, for example before the UI exits.
    /// </para>
    /// </remarks>
    public sealed class SettingsStore
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>How long after a read or write signals are not applied.</summary>
        public static readonly TimeSpan DefaultEchoWindow = TimeSpan.FromMilliseconds(250);

        private readonly ICoreClient? core;
        private readonly Action<Action> post;
        private readonly TimeSpan echoWindow;
        // One read or write at a time, so that a read cannot return what a write is replacing.
        private readonly SemaphoreSlim gate = new(1, 1);
        // Reads and writes waiting or running.
        private int busy;
        // Raised after each read or write; a window only ends when no newer one started.
        private int quietGeneration;
        private bool quiet;
        // A signal was not applied during a read, write or window: read again when they are over.
        private bool missed;
        // JSON of the settings this store wrote last, until their echo came: recognises that one signal.
        private string? lastWritten;
        // Writes that wait or run, in the order they were asked for.
        private readonly List<PendingWrite> pendingWrites = [];

        /// <param name="core">Client of lively-daemon, null when the core is not reachable.</param>
        /// <param name="post">Runs core events on the UI thread; inline when null.</param>
        /// <param name="echoWindow">See the remarks; <see cref="DefaultEchoWindow"/> when null.</param>
        public SettingsStore(ICoreClient? core, Action<Action>? post = null, TimeSpan? echoWindow = null)
        {
            this.core = core;
            this.post = post ?? (a => a());
            this.echoWindow = echoWindow ?? DefaultEchoWindow;
            if (core != null)
            {
                core.SettingsChanged += (_, settings) => this.post(() => OnSettingsSignal(settings));
                core.AvailableChanged += (_, available) => this.post(() => OnCoreAvailableChanged(available));
            }
        }

        /// <summary>The core's settings as last read, written or signalled; null until first read.</summary>
        public SettingsModel? Current { get; private set; }

        /// <summary>
        /// The settings as they will be once the pending writes succeed: a copy of <see cref="Current"/> with the change
        /// of each write that waits or runs applied, in order. <see cref="Current"/> itself when none is pending; null
        /// until first read. A write that fails is no longer pending, so its change is gone from here.
        /// </summary>
        public SettingsModel? Intended
        {
            get
            {
                if (Current == null || pendingWrites.Count == 0)
                {
                    return Current;
                }
                var settings = Copy(Current);
                foreach (var write in pendingWrites)
                {
                    try
                    {
                        write.Change(settings);
                    }
                    catch (Exception e)
                    {
                        // Its write fails the same way.
                        Logger.Debug("A pending settings change failed on the copy: " + e.Message);
                    }
                }
                return settings;
            }
        }

        /// <summary>True while a write waits or runs.</summary>
        public bool HasPendingWrites => pendingWrites.Count > 0;

        /// <summary>True once the settings were read from the core, until it goes away or <see cref="SetUnavailable"/>.</summary>
        public bool IsAvailable { get; private set; }

        /// <summary>True until the settings were first read or the core was found unavailable.</summary>
        public bool IsConnecting { get; private set; } = true;

        /// <summary><see cref="Current"/> was replaced: read, written by this UI or signalled by the core.</summary>
        public event EventHandler<SettingsModel>? Changed;

        /// <summary><see cref="IsAvailable"/> or <see cref="IsConnecting"/> changed.</summary>
        public event EventHandler? AvailableChanged;

        /// <summary>Reads the settings from the core; then <see cref="IsAvailable"/> is true. Errors are thrown.</summary>
        public Task LoadAsync()
        {
            return RunAsync(async () =>
            {
                // Applied before the gate opens: a read that a signal during this one starts must come after it.
                Apply(await RequireCore().GetSettingsAsync());
                SetAvailable(true);
                return true;
            });
        }

        /// <summary>
        /// Reads the settings from the core, lets <paramref name="change"/> change them and writes them back when it
        /// returns true. Errors are thrown; the settings are then as before.
        /// </summary>
        /// <param name="change">Changes the settings it is given and returns true, or returns false to write nothing.</param>
        /// <returns>True when the settings were written.</returns>
        public Task<bool> UpdateAsync(Func<SettingsModel, bool> change)
        {
            ArgumentNullException.ThrowIfNull(change);
            var write = new PendingWrite(change);
            pendingWrites.Add(write);
            write.Task = UpdateCoreAsync(write);
            return write.Task;
        }

        /// <summary>
        /// Completes once every write that waits or runs now is over, written or failed; it never throws. Writes asked
        /// for later are not waited for. The writes continue on the UI thread, which must not be blocked meanwhile.
        /// </summary>
        public Task WaitForWritesAsync()
        {
            if (pendingWrites.Count == 0)
            {
                return Task.CompletedTask;
            }
            return Task.WhenAll(pendingWrites.Select(w => w.Task)).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        private async Task<bool> UpdateCoreAsync(PendingWrite write)
        {
            try
            {
                return await WriteAsync(write.Change);
            }
            finally
            {
                pendingWrites.Remove(write);
            }
        }

        private Task<bool> WriteAsync(Func<SettingsModel, bool> change)
        {
            return RunAsync(async () =>
            {
                var client = RequireCore();
                var settings = await client.GetSettingsAsync();
                if (!change(settings))
                {
                    // Nothing to write, but the read is news when another client's change was not applied yet.
                    Apply(settings);
                    return false;
                }
                lastWritten = Serialize(settings);
                try
                {
                    await client.SetSettingsAsync(settings);
                }
                catch
                {
                    // The core may not have these settings: a signal that carries them is not this write's echo.
                    lastWritten = null;
                    throw;
                }
                Apply(settings);
                return true;
            });
        }

        /// <summary>Marks the settings unavailable, for example when the core could not be reached at start.</summary>
        public void SetUnavailable() => SetAvailable(false);

        private ICoreClient RequireCore() =>
            core ?? throw new InvalidOperationException("lively-daemon is not reachable.");

        private async Task<T> RunAsync<T>(Func<Task<T>> operation)
        {
            busy++;
            try
            {
                await gate.WaitAsync();
                try
                {
                    return await operation();
                }
                finally
                {
                    gate.Release();
                }
            }
            finally
            {
                busy--;
                if (busy == 0)
                {
                    StartQuietWindow();
                }
            }
        }

        private void StartQuietWindow()
        {
            var generation = ++quietGeneration;
            if (echoWindow <= TimeSpan.Zero)
            {
                EndQuietWindow(generation);
                return;
            }
            quiet = true;
            _ = Task.Delay(echoWindow).ContinueWith(_ => post(() => EndQuietWindow(generation)), TaskScheduler.Default);
        }

        private void EndQuietWindow(int generation)
        {
            if (generation != quietGeneration || busy > 0)
            {
                return; // a newer read or write has its own window
            }
            quiet = false;
            if (missed)
            {
                missed = false;
                _ = ReloadAsync("a settings change arrived while writing");
            }
        }

        private void OnSettingsSignal(SettingsModel settings)
        {
            if (busy > 0 || quiet)
            {
                if (lastWritten != null && Serialize(settings) == lastWritten)
                {
                    lastWritten = null; // the echo comes once; the same JSON again is another client's write
                }
                else
                {
                    missed = true;
                }
                return;
            }
            lastWritten = null;
            Apply(settings);
        }

        private void OnCoreAvailableChanged(bool available)
        {
            if (available)
            {
                _ = ReloadAsync("lively-daemon is back");
            }
            else
            {
                Logger.Info("lively-daemon went away; settings are unavailable until it is back.");
                SetAvailable(false);
            }
        }

        private async Task ReloadAsync(string reason)
        {
            Logger.Debug($"Reading the settings again: {reason}.");
            try
            {
                await LoadAsync();
            }
            catch (Exception e)
            {
                Logger.Error("Reading the settings failed: " + e.Message);
            }
        }

        private void Apply(SettingsModel settings)
        {
            Current = settings;
            Changed?.Invoke(this, settings);
        }

        private void SetAvailable(bool available)
        {
            if (IsAvailable == available && !IsConnecting)
            {
                return;
            }
            IsAvailable = available;
            IsConnecting = false;
            AvailableChanged?.Invoke(this, EventArgs.Empty);
        }

        private static string Serialize(SettingsModel settings) => JsonConvert.SerializeObject(settings, Formatting.None);

        private static SettingsModel Copy(SettingsModel settings) => JsonConvert.DeserializeObject<SettingsModel>(Serialize(settings))!;

        private sealed class PendingWrite(Func<SettingsModel, bool> change)
        {
            public Func<SettingsModel, bool> Change { get; } = change;

            public Task<bool> Task { get; set; } = System.Threading.Tasks.Task.FromResult(false);
        }
    }
}
