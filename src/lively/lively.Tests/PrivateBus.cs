using System.Diagnostics;

namespace lively.Tests;

/// <summary>
/// A dbus-daemon of the test's own, whose only activation files are the ones given. Tests that activate a service use
/// it instead of the session bus: there the user's activation files (~/.local/share/dbus-1/services) could start the
/// real lively-daemon.
/// </summary>
public sealed class PrivateBus : IDisposable
{
    private readonly TempDirectory tmp = new();
    private readonly Process process;

    private PrivateBus(IEnumerable<(string Name, string Exec)> services, IReadOnlyDictionary<string, string> environment)
    {
        var serviceDir = tmp.CreateDirectory("services");
        foreach (var (name, exec) in services)
        {
            File.WriteAllText(Path.Combine(serviceDir, name + ".service"), $"[D-BUS Service]\nName={name}\nExec={exec}\n");
        }
        var config = tmp.WriteFile($"""
            <!DOCTYPE busconfig PUBLIC "-//freedesktop//DTD D-Bus Bus Configuration 1.0//EN"
             "http://www.freedesktop.org/standards/dbus/1.0/busconfig.dtd">
            <busconfig>
              <type>session</type>
              <listen>unix:path={tmp.Combine("bus")}</listen>
              <servicedir>{serviceDir}</servicedir>
              <policy context="default">
                <allow send_destination="*" eavesdrop="true"/>
                <allow eavesdrop="true"/>
                <allow own="*"/>
              </policy>
            </busconfig>
            """, "bus.conf");

        var psi = new ProcessStartInfo("dbus-daemon")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add("--config-file=" + config);
        psi.ArgumentList.Add("--nofork");
        psi.ArgumentList.Add("--print-address");
        // Activated services inherit the bus's environment.
        psi.Environment["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + tmp.Combine("bus");
        foreach (var (key, value) in environment)
        {
            psi.Environment[key] = value;
        }

        var address = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        process = Process.Start(psi)!;
        // The first line is the address, printed once the bus listens; the rest is the services' output.
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data != null)
            {
                address.TrySetResult(e.Data.Trim());
            }
        };
        process.ErrorDataReceived += (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try
        {
            Address = address.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The bus's address, for <see cref="Tmds.DBus.Protocol.DBusConnection"/>.</summary>
    public string Address { get; }

    /// <summary>Starts a bus with an activation file per service.</summary>
    /// <param name="services">Bus name and <c>Exec=</c> line of each activation file.</param>
    /// <param name="environment">Set for the bus, and so for the services it starts.</param>
    public static PrivateBus Start(IEnumerable<(string Name, string Exec)> services,
        IReadOnlyDictionary<string, string>? environment = null) =>
        new(services, environment ?? new Dictionary<string, string>());

    /// <summary>Stops the bus and every service it started.</summary>
    public void Dispose()
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException)
        {
        }
        process.Dispose();
        tmp.Dispose();
    }
}
