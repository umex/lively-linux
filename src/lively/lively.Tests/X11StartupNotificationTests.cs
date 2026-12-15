using System.Text;
using lively.Services;
using Tmds.DBus.Protocol;

namespace lively.Tests;

/// <summary>The parts of handing an activation token to the X11 window manager that need no X server.</summary>
public sealed class X11StartupNotificationTests
{
    [Fact]
    public void TokenFrom_PrefersTheActivationToken()
    {
        Assert.Equal("xdg", X11StartupNotification.TokenFrom(new Dictionary<string, VariantValue>
        {
            ["desktop-startup-id"] = "startup",
            ["activation-token"] = "xdg",
        }));
        Assert.Equal("startup", X11StartupNotification.TokenFrom(new Dictionary<string, VariantValue> { ["desktop-startup-id"] = "startup" }));
    }

    [Fact]
    public void TokenFrom_NoneEmptyOrNotAString_IsNull()
    {
        Assert.Null(X11StartupNotification.TokenFrom(new Dictionary<string, VariantValue>()));
        Assert.Null(X11StartupNotification.TokenFrom(new Dictionary<string, VariantValue> { ["activation-token"] = "" }));
        Assert.Null(X11StartupNotification.TokenFrom(new Dictionary<string, VariantValue> { ["activation-token"] = 42 }));
    }

    [Fact]
    public void RemoveMessage_QuotesAndEscapesTheId()
    {
        Assert.Equal("remove: ID=\"kwin-12\"", X11StartupNotification.RemoveMessage("kwin-12"));
        Assert.Equal("remove: ID=\"a \\\"b\\\" \\\\c\"", X11StartupNotification.RemoveMessage("a \"b\" \\c"));
    }

    [Fact]
    public void Chunks_Are20BytesWithTheNulAndZeroPadding()
    {
        var message = X11StartupNotification.RemoveMessage("kwin-12");
        var chunks = X11StartupNotification.Chunks(message);

        Assert.All(chunks, c => Assert.Equal(20, c.Length));
        var joined = chunks.SelectMany(c => c).ToArray();
        Assert.Equal(message, Encoding.UTF8.GetString(joined, 0, Array.IndexOf(joined, (byte)0)));
        Assert.Equal(2, chunks.Count);
        Assert.All(joined[message.Length..], b => Assert.Equal(0, b));
    }

    [Fact]
    public void Chunks_ExactMultipleOf20_GetsAChunkForTheNul()
    {
        var chunks = X11StartupNotification.Chunks(new string('x', 20));

        Assert.Equal(2, chunks.Count);
        Assert.All(chunks[1], b => Assert.Equal(0, b));
    }

    [Fact]
    public void TakeTokenFromEnvironment_TakesItOnce()
    {
        var saved = (Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN"), Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID"));
        try
        {
            Environment.SetEnvironmentVariable("XDG_ACTIVATION_TOKEN", "xdg");
            Environment.SetEnvironmentVariable("DESKTOP_STARTUP_ID", "startup");

            Assert.Equal("xdg", X11StartupNotification.TakeTokenFromEnvironment());
            Assert.Null(Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN"));
            Assert.Null(Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID"));
            Assert.Null(X11StartupNotification.TakeTokenFromEnvironment());

            Environment.SetEnvironmentVariable("DESKTOP_STARTUP_ID", "startup");
            Assert.Equal("startup", X11StartupNotification.TakeTokenFromEnvironment());
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_ACTIVATION_TOKEN", saved.Item1);
            Environment.SetEnvironmentVariable("DESKTOP_STARTUP_ID", saved.Item2);
        }
    }
}
