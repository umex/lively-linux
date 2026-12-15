using lively.Core.Tray.DBus;
using Tmds.DBus.Protocol;

namespace lively.Core.Tray
{
    /// <summary>
    /// Serves com.canonical.dbusmenu for <see cref="TrayMenu"/>: the layout and properties come from the current
    /// <see cref="ITrayActions.State"/>, a "clicked" event runs the entry's action.
    /// </summary>
    /// <remarks>
    /// Methods run on the thread pool. Actions are started but not awaited, so the host gets its reply at once
    /// (opening the UI may wait for the UI or start it); their failures are logged.
    /// </remarks>
    internal sealed class TrayMenuHandler : DBusHandler, IdbusmenuHandler, IdbusmenuProperties
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>The layout's revision: the entries never change, only their properties.</summary>
        public const uint LayoutRevision = 1;

        private readonly ITrayActions actions;

        public TrayMenuHandler(DBusConnection connection, string path, ITrayActions actions)
            : base(connection, path, handlesChildPaths: false, synchronizationContext: new SynchronizationContext())
        {
            this.actions = actions;
        }

        public uint Version => 3;

        public string TextDirection => "ltr";

        public string Status => "normal";

        public string[] IconThemePath => [];

        /// <summary>Sends ItemsPropertiesUpdated for the entries that differ; nothing when none does.</summary>
        public void EmitChanges(TrayMenuState before, TrayMenuState after)
        {
            var changes = TrayMenu.Changes(before, after);
            if (changes.Length > 0)
            {
                Connection.EmitItemsPropertiesUpdated(Path, changes, []);
            }
        }

        public ValueTask<(uint Revision, (int, Dictionary<string, VariantValue>, VariantValue[]) Layout)> GetLayoutAsync(int parentId, int recursionDepth, string[] propertyNames)
        {
            var layout = TrayMenu.Layout(actions.State, parentId, recursionDepth, propertyNames);
            return ValueTask.FromResult((LayoutRevision, (layout.Id, layout.Properties, layout.Children)));
        }

        public ValueTask<(int, Dictionary<string, VariantValue>)[]> GetGroupPropertiesAsync(int[] ids, string[] propertyNames)
        {
            var state = actions.State;
            // An empty list means every item (the root included); unknown ids are left out, as libdbusmenu does.
            var wanted = ids.Length == 0 ? [TrayMenu.RootId, .. TrayMenu.Items(state).Select(i => i.Id)] : ids;
            var result = wanted
                .Where(TrayMenu.Exists)
                .Select(id => (id, TrayMenu.Properties(state, id, propertyNames)))
                .ToArray();
            return ValueTask.FromResult(result);
        }

        public ValueTask<VariantValue> GetPropertyAsync(int id, string name)
        {
            if (!TrayMenu.Exists(id))
            {
                throw new ArgumentException($"The tray menu has no entry {id}.");
            }
            return TrayMenu.Properties(actions.State, id, [name]).TryGetValue(name, out var value)
                ? ValueTask.FromResult(value)
                : throw new ArgumentException($"Entry {id} of the tray menu has no property \"{name}\".");
        }

        public ValueTask EventAsync(int id, string eventId, VariantValue data, uint timestamp)
        {
            if (!TrayMenu.Exists(id))
            {
                throw new ArgumentException($"The tray menu has no entry {id}.");
            }
            OnEvent(id, eventId);
            return ValueTask.CompletedTask;
        }

        public ValueTask<int[]> EventGroupAsync((int, string, VariantValue, uint)[] events)
        {
            var errors = new List<int>();
            foreach (var (id, eventId, _, _) in events)
            {
                if (TrayMenu.Exists(id))
                {
                    OnEvent(id, eventId);
                }
                else
                {
                    errors.Add(id);
                }
            }
            return ValueTask.FromResult(errors.ToArray());
        }

        /// <summary>No update needed: changes are sent as they happen.</summary>
        public ValueTask<bool> AboutToShowAsync(int id)
        {
            if (!TrayMenu.Exists(id))
            {
                throw new ArgumentException($"The tray menu has no entry {id}.");
            }
            return ValueTask.FromResult(false);
        }

        public ValueTask<(int[] UpdatesNeeded, int[] IdErrors)> AboutToShowGroupAsync(int[] ids)
        {
            return ValueTask.FromResult<(int[], int[])>(([], ids.Where(id => !TrayMenu.Exists(id)).ToArray()));
        }

        ValueTask IdbusmenuHandler.HandleGetPropertyAsync(IdbusmenuHandler.GetPropertyContext context) => context.Handle(this);

        ValueTask IdbusmenuHandler.HandleGetAllPropertiesAsync(IdbusmenuHandler.GetAllPropertiesContext context) => context.Handle(this);

        protected override void HandleException(MethodContext context, Exception ex)
        {
            if (ex is not ArgumentException and not DBusErrorReplyException)
            {
                Logger.Error($"Tray menu {context.Request.MemberAsString} failed: {ex}");
            }
            base.HandleException(context, ex);
        }

        /// <summary>Runs the entry's action for "clicked"; hover, opened and closed events need nothing.</summary>
        private void OnEvent(int id, string eventId)
        {
            if (eventId != "clicked")
            {
                return;
            }
            switch (id)
            {
                case TrayMenu.OpenId:
                    Logger.Info("Tray menu: Open Lively.");
                    _ = RunAsync(actions.OpenUiAsync, "Opening Lively");
                    break;
                case TrayMenu.PauseId:
                    var pause = !actions.State.Paused;
                    Logger.Info($"Tray menu: {(pause ? "pause" : "resume")} the wallpapers.");
                    _ = RunAsync(() => actions.SetPausedAsync(pause), pause ? "Pausing the wallpapers" : "Resuming the wallpapers");
                    break;
                case TrayMenu.CloseAllId:
                    Logger.Info("Tray menu: close all wallpapers.");
                    _ = RunAsync(actions.CloseAllWallpapersAsync, "Closing all wallpapers");
                    break;
                case TrayMenu.QuitId:
                    Logger.Info("Tray menu: Quit.");
                    // After the reply has been sent.
                    ThreadPool.QueueUserWorkItem(_ => actions.Quit());
                    break;
            }
        }

        private static async Task RunAsync(Func<Task> action, string what)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (ObjectDisposedException e)
            {
                Logger.Warn($"{what} after shutdown: {e.Message}");
            }
            catch (Exception e)
            {
                Logger.Error($"{what} from the tray failed: {e}");
            }
        }
    }
}
