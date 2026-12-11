using lively.Common;
using lively.Common.Helpers.Storage;
using lively.Models;

namespace lively.Tests;

public static class WallpaperFixture
{
    /// <summary>
    /// Writes a wallpaper folder (LivelyInfo.json, wallpaper file, thumbnail) and returns its path.
    /// </summary>
    public static string Create(TempDirectory root, string folderName, string title, WallpaperType type = WallpaperType.video)
    {
        var dir = root.CreateDirectory(folderName);
        File.WriteAllText(Path.Combine(dir, "wallpaper.mp4"), "video");
        File.WriteAllText(Path.Combine(dir, "thumb.jpg"), "image");
        JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(dir, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = title,
            Desc = "description of " + title,
            Type = type,
            FileName = "wallpaper.mp4",
            Thumbnail = "thumb.jpg",
        });
        return dir;
    }

    /// <summary>
    /// LivelyProperties.json shaped like upstream ones: one control of each type in a fixed order, an unknown field
    /// ("custom" on glow), and a slider without step, text or help (zoom). The folder dropdown lists
    /// "images" with "*.jpg|*.png" and selects "one.jpg".
    /// </summary>
    public const string LivelyPropertiesSample = """
        {
          "info": { "type": "label", "value": "Sample wallpaper settings" },
          "speed": { "type": "slider", "text": "Speed", "value": 50, "min": 0, "max": 100, "step": 1, "help": "Animation speed" },
          "glow": { "type": "checkbox", "text": "Glow", "value": true, "custom": 1 },
          "mode": { "type": "dropdown", "text": "Mode", "value": 1, "items": [ "a", "b", "c" ] },
          "tint": { "type": "color", "text": "Tint", "value": "#FF8800" },
          "caption": { "type": "textbox", "text": "Caption", "value": "hello" },
          "bg": { "type": "folderDropdown", "text": "Background", "value": "one.jpg", "folder": "images", "filter": "*.jpg|*.png", "help": "Background image" },
          "zoom": { "type": "slider", "value": 1.5, "min": 0.5, "max": 3 },
          "scale": { "type": "scalerDropdown", "value": 0, "items": [ "None", "Fill", "Uniform", "UniformFill" ] },
          "shuffle": { "type": "button", "text": "Shuffle", "value": "Shuffle now" }
        }
        """;

    /// <summary>Console line the <see cref="CreateWeb"/> page logs once it has drawn a frame.</summary>
    public const string WebPageReadyMessage = "fixture page drawing";

    /// <summary>
    /// Writes a web wallpaper folder (LivelyInfo.json without a thumbnail, index.html) and returns its path. The
    /// page animates a WebGL gradient with a highp fragment shader and logs <see cref="WebPageReadyMessage"/>.
    /// </summary>
    public static string CreateWeb(TempDirectory root, string folderName, string title) => CreateWeb(root.Path, folderName, title);

    /// <inheritdoc cref="CreateWeb(TempDirectory, string, string)"/>
    public static string CreateWeb(string parent, string folderName, string title)
    {
        var dir = Path.Combine(parent, folderName);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.html"), WebPage);
        JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(dir, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = title,
            Desc = "web page " + title,
            Type = WallpaperType.web,
            FileName = "index.html",
            Thumbnail = null,
        });
        return dir;
    }

    /// <summary>
    /// Writes a web wallpaper with <see cref="LivelyPropertiesSample"/> (LivelyInfo.json with
    /// <paramref name="arguments"/>, LivelyProperties.json, images/one.jpg, images/two.png, images/skip.txt,
    /// index.html) and returns its path. The page logs <c>prop &lt;name&gt;=&lt;JSON value&gt;</c> for each
    /// livelyPropertyListener call, <c>playback &lt;data&gt;</c> for each livelyWallpaperPlaybackChanged call,
    /// <c>track &lt;data&gt;</c> for each livelyCurrentTrack call and <see cref="WebPageReadyMessage"/> once after its
    /// first frame.
    /// </summary>
    public static string CreateLivelyProperties(TempDirectory root, string folderName, string title, string? arguments = null,
        WallpaperType type = WallpaperType.web)
    {
        var dir = root.CreateDirectory(folderName);
        File.WriteAllText(Path.Combine(dir, "index.html"), PropertiesPage);
        File.WriteAllText(Path.Combine(dir, "LivelyProperties.json"), LivelyPropertiesSample);
        var images = Path.Combine(dir, "images");
        Directory.CreateDirectory(images);
        File.WriteAllText(Path.Combine(images, "one.jpg"), "1");
        File.WriteAllText(Path.Combine(images, "two.png"), "2");
        File.WriteAllText(Path.Combine(images, "skip.txt"), "3");
        JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(dir, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = title,
            Desc = "web page " + title,
            Type = type,
            FileName = "index.html",
            Thumbnail = null,
            Arguments = arguments,
        });
        return dir;
    }

    /// <summary>Console line the <see cref="CreateAudioVisualizer"/> page logs on its first livelyAudioListener call.</summary>
    public const string AudioFrameMessage = "audio 128 true";

    /// <summary>
    /// Writes a webaudio wallpaper (LivelyInfo.json with <c>--audio</c>, no thumbnail, index.html) and returns its
    /// path. The page defines livelyAudioListener and logs, on its first call only, <c>audio &lt;length&gt;
    /// &lt;every value a finite number &gt;= 0&gt;</c> (<see cref="AudioFrameMessage"/> when the frame is right; the
    /// values are upstream's uncapped magnitudes), and
    /// <see cref="WebPageReadyMessage"/> once after its first frame.
    /// </summary>
    public static string CreateAudioVisualizer(TempDirectory root, string folderName, string title)
    {
        var dir = root.CreateDirectory(folderName);
        File.WriteAllText(Path.Combine(dir, "index.html"), AudioPage);
        JsonStorage<LivelyInfoModel>.StoreData(Path.Combine(dir, "LivelyInfo.json"), new LivelyInfoModel
        {
            Title = title,
            Desc = "audio visualizer " + title,
            Type = WallpaperType.webaudio,
            FileName = "index.html",
            Thumbnail = null,
            Arguments = "--audio",
        });
        return dir;
    }

    /// <summary>
    /// Writes a web wallpaper folder (LivelyInfo.json without a thumbnail, index.html) and returns its path. The page
    /// logs <c>mouse &lt;type&gt; &lt;clientX&gt; &lt;clientY&gt;</c> for every mousedown and mouseup, and for a mousemove
    /// only when it is at <paramref name="x"/>, <paramref name="y"/>, so the user's own pointer moving over the
    /// desktop cannot flood the player's console limit. Logs <see cref="WebPageReadyMessage"/> once after its first
    /// frame.
    /// </summary>
    public static string CreateWebMouseLogger(TempDirectory root, string folderName, string title, int x, int y)
    {
        var dir = CreateWeb(root, folderName, title);
        File.WriteAllText(Path.Combine(dir, "index.html"), MousePage
            .Replace("EXPECTED_X", x.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("EXPECTED_Y", y.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));
        return dir;
    }

    private const string MousePage = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <title>lively mouse test page</title>
        <style>html, body { margin: 0; height: 100%; background: #000; }</style>
        </head>
        <body>
        <script>
        const log = e => console.log('mouse ' + e.type + ' ' + e.clientX + ' ' + e.clientY);
        addEventListener('mousedown', log);
        addEventListener('mouseup', log);
        addEventListener('mousemove', e => {
          if (e.clientX === EXPECTED_X && e.clientY === EXPECTED_Y) log(e);
        });
        let logged = false;
        function frame() {
          if (!logged) {
            logged = true;
            console.log('fixture page drawing');
          }
          requestAnimationFrame(frame);
        }
        requestAnimationFrame(frame);
        </script>
        </body>
        </html>
        """;

    // Few console lines per load: the player forwards at most 20 at once, then 5 per second.
    private const string AudioPage = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <title>lively audio test page</title>
        <style>html, body { margin: 0; height: 100%; background: #000; }</style>
        </head>
        <body>
        <script>
        let heard = false;
        function livelyAudioListener(a) {
          if (heard) return;
          heard = true;
          console.log('audio ' + a.length + ' ' + a.every(x => typeof x === 'number' && Number.isFinite(x) && x >= 0));
        }
        let logged = false;
        function frame() {
          if (!logged) {
            logged = true;
            console.log('fixture page drawing');
          }
          requestAnimationFrame(frame);
        }
        requestAnimationFrame(frame);
        </script>
        </body>
        </html>
        """;

    private const string PropertiesPage = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <title>lively properties test page</title>
        <style>html, body { margin: 0; height: 100%; background: #000; }</style>
        </head>
        <body>
        <script>
        function livelyPropertyListener(n, v) { console.log('prop ' + n + '=' + JSON.stringify(v)); }
        function livelyWallpaperPlaybackChanged(d) { console.log('playback ' + d); }
        function livelyCurrentTrack(d) { console.log('track ' + d); }
        let logged = false;
        function frame() {
          if (!logged) {
            logged = true;
            console.log('fixture page drawing');
          }
          requestAnimationFrame(frame);
        }
        requestAnimationFrame(frame);
        </script>
        </body>
        </html>
        """;

    private const string WebPage = """
        <!doctype html>
        <html>
        <head>
        <meta charset="utf-8">
        <title>lively test page</title>
        <style>html, body { margin: 0; height: 100%; overflow: hidden; background: #000; } canvas { display: block; width: 100vw; height: 100vh; }</style>
        </head>
        <body>
        <canvas id="c"></canvas>
        <script>
        const canvas = document.getElementById('c');
        const gl = canvas.getContext('webgl');
        const vertex = 'attribute vec2 p; void main() { gl_Position = vec4(p, 0.0, 1.0); }';
        const fragment = 'precision highp float; uniform float t; uniform vec2 r;'
            + 'void main() { vec2 uv = gl_FragCoord.xy / r;'
            + ' gl_FragColor = vec4(0.5 + 0.5 * cos(t + uv.x * 3.0), 0.3 + 0.3 * sin(t * 0.7 + uv.y * 4.0), 0.6, 1.0); }';
        function compile(type, source) {
          const shader = gl.createShader(type);
          gl.shaderSource(shader, source);
          gl.compileShader(shader);
          return shader;
        }
        const program = gl.createProgram();
        gl.attachShader(program, compile(gl.VERTEX_SHADER, vertex));
        gl.attachShader(program, compile(gl.FRAGMENT_SHADER, fragment));
        gl.linkProgram(program);
        gl.useProgram(program);
        gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
        gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-1, -1, 1, -1, -1, 1, 1, 1]), gl.STATIC_DRAW);
        const position = gl.getAttribLocation(program, 'p');
        gl.enableVertexAttribArray(position);
        gl.vertexAttribPointer(position, 2, gl.FLOAT, false, 0, 0);
        const time = gl.getUniformLocation(program, 't');
        const resolution = gl.getUniformLocation(program, 'r');
        let logged = false;
        function frame(ms) {
          canvas.width = innerWidth * devicePixelRatio;
          canvas.height = innerHeight * devicePixelRatio;
          gl.viewport(0, 0, canvas.width, canvas.height);
          gl.uniform1f(time, ms / 1000);
          gl.uniform2f(resolution, canvas.width, canvas.height);
          gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
          if (!logged) {
            logged = true;
            console.log('fixture page drawing');
          }
          requestAnimationFrame(frame);
        }
        requestAnimationFrame(frame);
        </script>
        </body>
        </html>
        """;
}
