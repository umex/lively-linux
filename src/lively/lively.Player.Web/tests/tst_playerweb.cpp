// Unit tests of lively-player-web's Qt Core-only helpers (AudioSpectrum, Options, PageScript, LivelyProperties,
// Protocol, SpanLayout).

#include "AudioSpectrum.h"
#include "LivelyProperties.h"
#include "Options.h"
#include "PageScript.h"
#include "Protocol.h"
#include "SpanLayout.h"

#include <QDir>
#include <QFile>
#include <QJsonArray>
#include <QJsonDocument>
#include <QTemporaryDir>
#include <QTest>

#include <cmath>
#include <complex>
#include <cstdint>
#include <limits>
#include <numbers>
#include <vector>

using namespace Qt::StringLiterals;

namespace {

Command command(const QByteArray &line)
{
    const ParseResult result = parseCommand(line);
    if (!result.command)
        qFatal("bad test command %s: %s", line.constData(), qPrintable(result.error));
    return *result.command;
}

// The required arguments plus extra.
Options parseWith(const QStringList &extra)
{
    return Options::parse(QStringList{u"--wallpaper-url"_s, u"/tmp/page/index.html"_s, u"--wallpaper-output"_s,
                                      u"DP-1"_s} + extra);
}

const char *dump(const QJsonValue &value)
{
    static QByteArray text;
    text = QJsonDocument(QJsonArray{value}).toJson(QJsonDocument::Compact);
    return text.constData();
}

// frames frames of offset + amplitude * sin(2 pi frequency t) at 48 kHz, the same sample in each of channels
// interleaved channels.
std::vector<float> tone(double frequency, float amplitude, int channels = 2, float offset = 0.0f,
                        std::size_t frames = AudioSpectrum::BlockFrames)
{
    std::vector<float> samples;
    samples.reserve(frames * static_cast<std::size_t>(channels));
    for (std::size_t i = 0; i < frames; ++i) {
        const double t = static_cast<double>(i) / 48000.0;
        const float value = offset + amplitude * static_cast<float>(std::sin(2.0 * std::numbers::pi * frequency * t));
        for (int c = 0; c < channels; ++c)
            samples.push_back(value);
    }
    return samples;
}

// The tone of the spectrum tests: exactly 20 cycles in a 2048-frame block, 20 * 48000 / 2048 = 468.75 Hz. The
// interleaved series runs at 96000 samples a second, so it is bin 20 * 96000 / 4096 = 20 of the 4096-point
// transform, with no leakage into the other bins.
constexpr std::size_t toneBin = 20;
constexpr double toneFrequency = toneBin * 48000.0 / AudioSpectrum::BlockFrames;

// The page value a single frame of that tone with L = R gives at toneBin and toneBin + 1, worked out by hand:
// - one channel s_n has a 2048-point DFT with |S_20| = amplitude * 2048 / 2;
// - the interleaved series repeats each sample (x_2n = x_2n+1 = s_n), so X_k = (1 + e^(-2 pi i k / 4096)) S_k
//   and |X_20| = 2 cos(pi * 20 / 4096) |S_20|, while X_19 = X_21 = 0;
// - the magnitude is vs[20] = |X_20| * sqrt(4800) / 4096 (vs[19] = vs[21] = 0);
// - out[20] = (vs[19] + vs[20]) / 4 and out[21] = (vs[20] + vs[21]) / 4, both vs[20] / 4.
// That is amplitude * sqrt(4800) / 8 * cos(pi * 20 / 4096), 8.6597 at full scale (upstream: sqrt(4800) / 8).
double toneValue(double amplitude)
{
    const double channelBin = amplitude * static_cast<double>(AudioSpectrum::BlockFrames) / 2.0;
    const double interleavedBin =
        2.0 * std::cos(std::numbers::pi * static_cast<double>(toneBin) / static_cast<double>(AudioSpectrum::FftSize))
        * channelBin;
    const double magnitude = interleavedBin * std::sqrt(static_cast<double>(AudioSpectrum::UpstreamLength))
                             / static_cast<double>(AudioSpectrum::FftSize);
    return magnitude / 4.0;
}

// The user's three monitors: two 1440p side by side and a 1080p to their right, centred vertically.
QList<SpanOutput> threeOutputs()
{
    return {
        {u"DP-1"_s, QRect(0, 0, 2560, 1440), 1.0},
        {u"DP-3"_s, QRect(2560, 0, 2560, 1440), 1.0},
        {u"DP-2"_s, QRect(5120, 360, 1920, 1080), 1.0},
    };
}

bool near(float actual, float expected, float tolerance)
{
    return std::abs(actual - expected) < tolerance;
}

}  // namespace

class TestPlayerWeb : public QObject
{
    Q_OBJECT

private slots:
    void pageCall_escapesQuotesAndNewlines();
    void pageCall_stringVsNumberVsNull();
    void pageCall_rejectsBadName();
    void pageCall_stringArgumentIsOneQuotedString();

    void topLevelKeys_keepsFileOrder_ignoresNestedAndEscapedKeys();

    void restoreCalls_typesAndOrder();
    void restoreCalls_skipsButtonLabelUnknown();
    void restoreCalls_folderDropdownMissingFileIsNull();
    void restoreCalls_wrongValueTypeIsSkipped();
    void restoreCalls_invalidJsonReportsError();
    void restoreCalls_nonObjectRootReportsError();

    void callForCommand_eachLpType();
    void callForCommand_buttonIsDefaultIsRestoreAll();
    void callForCommand_buttonPressIsTrue();
    void callForCommand_missingNameIsError();
    void callForCommand_wrongValueTypeIsError();
    void callForCommand_emptyFolderDropdownIsNull();
    void callForCommand_otherTypeIsError();

    void options_pauseEventBareIsTrue();
    void options_pauseEventFalse();
    void options_pauseEventBadValueIsFalse();
    void options_propertyPath();
    void options_audioBareIsTrue();
    void options_audioFalse();
    void options_audioBadValueIsFalse();
    void options_nowPlayingBareIsTrue();
    void options_nowPlayingFalse();
    void options_spanList();
    void options_spanAllowsMissingOutput();
    void options_spanEmptyNameIsError();
    void options_spanRepeatedNameIsError();
    void options_spanTrimsSpaces();

    void spanLayout_threeOutputsOneOffset();
    void spanLayout_negativeOrigin();
    void spanLayout_mixedDpr();
    void spanLayout_toPageMapsOffsets();
    void spanLayout_emptyIsInvalid();
    void spanLayout_unknownNameIsIdentity();

    void fft_matchesNaiveDft();
    void spectrum_silenceIsZero();
    void spectrum_fullScaleSineAtItsBinAndTheNext();
    void spectrum_amplitudeScalesLinearly();
    void spectrum_dcIsAtIndexZero();
    void spectrum_averagesTwoFrames();
    void spectrum_has128UncappedOutputs();
    void spectrum_monoIsStereoWithEqualChannels();
    void spectrum_nonFiniteSamplesAreSilence();

private:
    void expectCall(const CommandCall &call, const QString &name, const QJsonValue &value);
    void expectError(const CommandCall &call, const QString &part);
};

void TestPlayerWeb::expectCall(const CommandCall &call, const QString &name, const QJsonValue &value)
{
    const auto *property = std::get_if<PropertyCall>(&call);
    if (!property) {
        const auto *error = std::get_if<QString>(&call);
        QFAIL(qPrintable(u"expected a PropertyCall, got "_s + (error ? *error : u"RestoreAll"_s)));
    }
    QCOMPARE(property->name, name);
    QCOMPARE(property->value.type(), value.type());
    QVERIFY2(property->value == value, dump(property->value));
}

void TestPlayerWeb::expectError(const CommandCall &call, const QString &part)
{
    const auto *error = std::get_if<QString>(&call);
    QVERIFY2(error, "expected an error");
    QVERIFY2(error->contains(part), qPrintable(*error));
}

void TestPlayerWeb::pageCall_escapesQuotesAndNewlines()
{
    const QString text = u"say \"hi\"\nthen </script>"_s;
    const QString script = pageCall("livelyPropertyListener"_L1, {u"name"_s, text});
    QVERIFY(script.contains(u"typeof livelyPropertyListener==='function'"_s));
    QVERIFY(script.contains(uR"(livelyPropertyListener("name","say \"hi\"\nthen </script>"))"_s));
    QVERIFY(!script.contains(u'\n'));

    // The argument text is valid JSON that decodes back to the original string.
    const qsizetype begin = script.indexOf(u"(\"name\","_s) + 1;
    const qsizetype end = script.lastIndexOf(u");})()"_s);
    const QByteArray arguments = '[' + script.mid(begin, end - begin).toUtf8() + ']';
    const QJsonArray decoded = QJsonDocument::fromJson(arguments).array();
    QCOMPARE(decoded.size(), 2);
    QCOMPARE(decoded.at(1).toString(), text);
}

void TestPlayerWeb::pageCall_stringVsNumberVsNull()
{
    QCOMPARE(pageCall("livelyPropertyListener"_L1, {u"speed"_s, 75}),
             u"(function(){if(typeof livelyPropertyListener==='function')livelyPropertyListener(\"speed\",75);})()"_s);
    QCOMPARE(pageCall("f"_L1, {QJsonValue(QJsonValue::Null)}), u"(function(){if(typeof f==='function')f(null);})()"_s);
    QCOMPARE(pageCall("f"_L1, {true, 1.5, QJsonObject{{u"a"_s, 1}}}),
             u"(function(){if(typeof f==='function')f(true,1.5,{\"a\":1});})()"_s);
    QCOMPARE(pageCall("_f$1"_L1, {}), u"(function(){if(typeof _f$1==='function')_f$1();})()"_s);
}

void TestPlayerWeb::pageCall_stringArgumentIsOneQuotedString()
{
    // livelyCurrentTrack gets the JSON text as one string, which the page parses itself.
    const QString json = u"{\"Title\":\"a \\\"b\\\"\"}"_s;
    QCOMPARE(json, uR"({"Title":"a \"b\""})"_s);
    const QString call = uR"(livelyCurrentTrack("{\"Title\":\"a \\\"b\\\"\"}"))"_s;
    QCOMPARE(pageCall("livelyCurrentTrack"_L1, {json}),
             u"(function(){if(typeof livelyCurrentTrack==='function')"_s + call + u";})()"_s);
    QCOMPARE(pageCall("livelyCurrentTrack"_L1, {u"null"_s}),
             u"(function(){if(typeof livelyCurrentTrack==='function')livelyCurrentTrack(\"null\");})()"_s);
}

void TestPlayerWeb::pageCall_rejectsBadName()
{
    QVERIFY(pageCall(""_L1, {}).isEmpty());
    QVERIFY(pageCall("1f"_L1, {}).isEmpty());
    QVERIFY(pageCall("a.b"_L1, {}).isEmpty());
    QVERIFY(pageCall("f()"_L1, {}).isEmpty());
    QVERIFY(pageCall("alert(1);f"_L1, {}).isEmpty());
    QVERIFY(pageCall("f g"_L1, {}).isEmpty());
}

void TestPlayerWeb::topLevelKeys_keepsFileOrder_ignoresNestedAndEscapedKeys()
{
    const QByteArray json = R"({
  "zeta": {"type": "slider", "nested": {"inner": 1}, "list": [{"inList": 2}, "x"]},
  "al\"pha": {"text": "has \"fake\": 1 inside", "value": "a { [ b"},
  "mid" : 3
})";
    QCOMPARE(topLevelKeys(json), (QStringList{u"zeta"_s, u"al\"pha"_s, u"mid"_s}));

    QCOMPARE(topLevelKeys("[1, 2]"), QStringList());
    QCOMPARE(topLevelKeys("{}"), QStringList());
    // Malformed input gives the keys read so far.
    QCOMPARE(topLevelKeys(R"({"a": 1, "b": "unterminated)"), (QStringList{u"a"_s, u"b"_s}));
    QCOMPARE(topLevelKeys(R"({"a": 1, "b)"), QStringList{u"a"_s});
}

void TestPlayerWeb::restoreCalls_typesAndOrder()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    QVERIFY(QDir(dir.path()).mkdir(u"images"_s));
    QFile image(dir.filePath(u"images/one.jpg"_s));
    QVERIFY(image.open(QIODevice::WriteOnly));
    image.close();

    const QByteArray json = R"({
  "title": {"type": "label", "value": "Settings"},
  "speed": {"type": "slider", "value": 50, "min": 0, "max": 100, "step": 1},
  "rain": {"type": "checkbox", "value": true},
  "mode": {"type": "dropdown", "value": 1, "items": ["a", "b"]},
  "tint": {"type": "color", "value": "#FF8800"},
  "caption": {"type": "textbox", "value": "hello"},
  "background": {"type": "folderDropdown", "value": "one.jpg", "folder": "images/", "filter": "*.jpg"},
  "reset": {"type": "button", "value": "Reset"}
})";
    QString error = u"stale"_s;
    const auto calls = restoreCalls(json, dir.path(), &error);
    QVERIFY(error.isEmpty());
    QCOMPARE(calls.size(), 6u);

    const std::vector<std::pair<QString, QJsonValue>> expected = {
        {u"speed"_s, 50.0},
        {u"rain"_s, true},
        {u"mode"_s, 1},
        {u"tint"_s, u"#FF8800"_s},
        {u"caption"_s, u"hello"_s},
        {u"background"_s, u"images/one.jpg"_s},
    };
    for (std::size_t i = 0; i < expected.size(); ++i) {
        QCOMPARE(calls[i].name, expected[i].first);
        QCOMPARE(calls[i].value.type(), expected[i].second.type());
        QVERIFY2(calls[i].value == expected[i].second, dump(calls[i].value));
    }
    QVERIFY(calls[2].value.isDouble());
    QCOMPARE(calls[2].value.toInt(), 1);
}

void TestPlayerWeb::restoreCalls_skipsButtonLabelUnknown()
{
    const QByteArray json = R"({
  "b": {"type": "button", "value": "Press"},
  "l": {"type": "label", "value": "Text"},
  "u": {"type": "spinner", "value": 3},
  "n": {"value": 3},
  "p": 42,
  "s": {"type": "Scalerdropdown", "value": 2},
  "c": {"type": "CHECKBOX", "value": false}
})";
    QString error;
    const auto calls = restoreCalls(json, QDir::tempPath(), &error);
    QVERIFY(error.isEmpty());
    QCOMPARE(calls.size(), 2u);
    QCOMPARE(calls[0].name, u"s"_s);
    QVERIFY(calls[0].value == QJsonValue(2));
    QCOMPARE(calls[1].name, u"c"_s);
    QVERIFY(calls[1].value == QJsonValue(false));
}

void TestPlayerWeb::restoreCalls_folderDropdownMissingFileIsNull()
{
    QTemporaryDir dir;
    QVERIFY(dir.isValid());
    QVERIFY(QDir(dir.path()).mkdir(u"images"_s));  // a directory is not a file

    const QByteArray json = R"({
  "missing": {"type": "folderDropdown", "value": "gone.jpg", "folder": "images"},
  "empty": {"type": "folderDropdown", "value": "", "folder": "images"},
  "dir": {"type": "folderDropdown", "value": "images", "folder": ""},
  "noFolder": {"type": "folderDropdown", "value": "gone.jpg"}
})";
    QString error;
    const auto calls = restoreCalls(json, dir.path(), &error);
    QVERIFY(error.isEmpty());
    QCOMPARE(calls.size(), 3u);
    QCOMPARE(calls[0].name, u"missing"_s);
    QCOMPARE(calls[1].name, u"empty"_s);
    QCOMPARE(calls[2].name, u"dir"_s);
    for (const auto &call : calls)
        QVERIFY2(call.value.isNull(), dump(call.value));
}

void TestPlayerWeb::restoreCalls_wrongValueTypeIsSkipped()
{
    const QByteArray json = R"({
  "a": {"type": "slider", "value": "50"},
  "b": {"type": "checkbox", "value": 1},
  "c": {"type": "dropdown", "value": 1.5},
  "d": {"type": "color", "value": 16746496},
  "e": {"type": "textbox", "value": null},
  "f": {"type": "folderDropdown", "value": 3, "folder": "images"},
  "g": {"type": "slider"},
  "ok": {"type": "textbox", "value": ""}
})";
    QString error;
    const auto calls = restoreCalls(json, QDir::tempPath(), &error);
    QVERIFY(error.isEmpty());
    QCOMPARE(calls.size(), 1u);
    QCOMPARE(calls[0].name, u"ok"_s);
    QVERIFY(calls[0].value == QJsonValue(u""_s));
}

void TestPlayerWeb::restoreCalls_invalidJsonReportsError()
{
    QString error;
    const auto calls = restoreCalls("{\n  \"a\": {\"type\": \"slider\", \"value\": 1},\n  \"b\": oops\n}", {}, &error);
    QVERIFY(calls.empty());
    QVERIFY2(error.startsWith(u"line 3"_s), qPrintable(error));

    QVERIFY(restoreCalls("", {}, nullptr).empty());  // no error pointer: still safe
}

void TestPlayerWeb::restoreCalls_nonObjectRootReportsError()
{
    QString error;
    QVERIFY(restoreCalls("[{\"type\": \"slider\", \"value\": 1}]", {}, &error).empty());
    QVERIFY(!error.isEmpty());
}

void TestPlayerWeb::callForCommand_eachLpType()
{
    expectCall(callForCommand(command(R"({"Type":12,"Name":"speed","Value":75.0,"Step":1.0})")), u"speed"_s, 75.0);
    expectCall(callForCommand(command(R"({"Type":13,"Name":"caption","Value":"hi \"there\""})")), u"caption"_s,
               u"hi \"there\""_s);
    expectCall(callForCommand(command(R"({"Type":14,"Name":"mode","Value":2})")), u"mode"_s, 2);
    expectCall(callForCommand(command(R"({"Type":15,"Name":"bg","Value":"images/one.jpg"})")), u"bg"_s,
               u"images/one.jpg"_s);
    expectCall(callForCommand(command(R"({"Type":17,"Name":"tint","Value":"#FF8800"})")), u"tint"_s, u"#FF8800"_s);
    expectCall(callForCommand(command(R"({"Type":18,"Name":"rain","Value":false})")), u"rain"_s, false);
    expectCall(callForCommand(command(R"({"Type":19,"Name":"scale","Value":3})")), u"scale"_s, 3);
    expectCall(callForCommand(command(R"({"Type":"lp_slider","Name":"speed","Value":0.25})")), u"speed"_s, 0.25);
}

void TestPlayerWeb::callForCommand_buttonIsDefaultIsRestoreAll()
{
    const CommandCall call = callForCommand(command(R"({"Type":16,"Name":"lively_default_settings_reload","IsDefault":true})"));
    QVERIFY(std::holds_alternative<RestoreAll>(call));
    QVERIFY(std::holds_alternative<RestoreAll>(callForCommand(command(R"({"Type":16,"IsDefault":true})"))));
}

void TestPlayerWeb::callForCommand_buttonPressIsTrue()
{
    expectCall(callForCommand(command(R"({"Type":16,"Name":"reset","IsDefault":false})")), u"reset"_s, true);
    expectCall(callForCommand(command(R"({"Type":16,"Name":"reset"})")), u"reset"_s, true);
    expectError(callForCommand(command(R"({"Type":16,"Name":"reset","IsDefault":"yes"})")), u"IsDefault"_s);
}

void TestPlayerWeb::callForCommand_missingNameIsError()
{
    expectError(callForCommand(command(R"({"Type":12,"Value":1})")), u"lp_slider: \"Name\""_s);
    expectError(callForCommand(command(R"({"Type":18,"Name":"","Value":true})")), u"lp_chekbox: \"Name\""_s);
    expectError(callForCommand(command(R"({"Type":16,"Name":5,"IsDefault":false})")), u"lp_button: \"Name\""_s);
}

void TestPlayerWeb::callForCommand_wrongValueTypeIsError()
{
    expectError(callForCommand(command(R"({"Type":12,"Name":"a","Value":"75"})")), u"lp_slider: \"Value\""_s);
    expectError(callForCommand(command(R"({"Type":12,"Name":"a"})")), u"lp_slider: \"Value\""_s);
    expectError(callForCommand(command(R"({"Type":13,"Name":"a","Value":5})")), u"lp_textbox: \"Value\""_s);
    expectError(callForCommand(command(R"({"Type":14,"Name":"a","Value":1.5})")), u"lp_dropdown: \"Value\""_s);
    expectError(callForCommand(command(R"({"Type":15,"Name":"a","Value":true})")), u"lp_fdropdown: \"Value\""_s);
    expectError(callForCommand(command(R"({"Type":17,"Name":"a","Value":null})")), u"lp_cpicker: \"Value\""_s);
    expectError(callForCommand(command(R"({"Type":18,"Name":"a","Value":"true"})")), u"lp_chekbox: \"Value\""_s);
    expectError(callForCommand(command(R"({"Type":19,"Name":"a","Value":"2"})")),
                u"lp_dropdown_scaler: \"Value\""_s);
}

void TestPlayerWeb::callForCommand_emptyFolderDropdownIsNull()
{
    expectCall(callForCommand(command(R"({"Type":15,"Name":"bg","Value":""})")), u"bg"_s, QJsonValue::Null);
    expectCall(callForCommand(command(R"({"Type":15,"Name":"bg"})")), u"bg"_s, QJsonValue::Null);
    expectCall(callForCommand(command(R"({"Type":15,"Name":"bg","Value":null})")), u"bg"_s, QJsonValue::Null);
}

void TestPlayerWeb::callForCommand_otherTypeIsError()
{
    expectError(callForCommand(command(R"({"Type":9,"Volume":50})")), u"cmd_volume"_s);
    expectError(callForCommand(command(R"({"Type":10})")), u"lsp_perfcntr"_s);
}

void TestPlayerWeb::options_pauseEventBareIsTrue()
{
    QVERIFY(!parseWith({}).pauseEvent);

    // Last, and followed by another option, which still applies.
    Options o = parseWith({u"--wallpaper-pause-event"_s});
    QVERIFY(o.error.isEmpty());
    QVERIFY(o.pauseEvent);
    o = parseWith({u"--wallpaper-pause-event"_s, u"--wallpaper-volume"_s, u"40"_s});
    QVERIFY(o.pauseEvent);
    QCOMPARE(o.volume, 40);
    QVERIFY(o.warnings.isEmpty());

    QVERIFY(parseWith({u"--wallpaper-pause-event"_s, u"true"_s}).pauseEvent);
    QVERIFY(parseWith({u"--wallpaper-pause-event"_s, u"TRUE"_s}).pauseEvent);
    QVERIFY(parseWith({u"--wallpaper-pause-event"_s, u"1"_s}).pauseEvent);
}

void TestPlayerWeb::options_pauseEventFalse()
{
    for (const QString &value : {u"false"_s, u"False"_s, u"0"_s}) {
        const Options o = parseWith({u"--wallpaper-pause-event"_s, value});
        QVERIFY2(!o.pauseEvent, qPrintable(value));
        QVERIFY(o.warnings.isEmpty());
    }
}

void TestPlayerWeb::options_pauseEventBadValueIsFalse()
{
    const Options o = parseWith({u"--wallpaper-pause-event"_s, u"yes"_s});
    QVERIFY(o.error.isEmpty());
    QVERIFY(!o.pauseEvent);
    QCOMPARE(o.warnings.size(), 1);
    QVERIFY2(o.warnings.first().contains(u"--wallpaper-pause-event \"yes\""_s), qPrintable(o.warnings.first()));
}

void TestPlayerWeb::options_propertyPath()
{
    QVERIFY(parseWith({}).propertyPath.isEmpty());
    const Options o = parseWith({u"--wallpaper-property"_s, u"/tmp/props/LivelyProperties.json"_s,
                                 u"--wallpaper-unknown"_s, u"x"_s});
    QVERIFY(o.error.isEmpty());
    QCOMPARE(o.propertyPath, u"/tmp/props/LivelyProperties.json"_s);
    QVERIFY(o.warnings.isEmpty());
}

void TestPlayerWeb::options_audioBareIsTrue()
{
    QVERIFY(!parseWith({}).audio);

    // Last, and followed by another option, which still applies.
    Options o = parseWith({u"--wallpaper-audio"_s});
    QVERIFY(o.error.isEmpty());
    QVERIFY(o.audio);
    o = parseWith({u"--wallpaper-audio"_s, u"--wallpaper-volume"_s, u"40"_s});
    QVERIFY(o.audio);
    QCOMPARE(o.volume, 40);
    QVERIFY(o.warnings.isEmpty());

    QVERIFY(parseWith({u"--wallpaper-audio"_s, u"true"_s}).audio);
    QVERIFY(parseWith({u"--wallpaper-audio"_s, u"TRUE"_s}).audio);
    QVERIFY(parseWith({u"--wallpaper-audio"_s, u"1"_s}).audio);
}

void TestPlayerWeb::options_audioFalse()
{
    for (const QString &value : {u"false"_s, u"False"_s, u"0"_s}) {
        const Options o = parseWith({u"--wallpaper-audio"_s, value});
        QVERIFY2(!o.audio, qPrintable(value));
        QVERIFY(o.warnings.isEmpty());
    }
}

void TestPlayerWeb::options_audioBadValueIsFalse()
{
    const Options o = parseWith({u"--wallpaper-audio"_s, u"yes"_s});
    QVERIFY(o.error.isEmpty());
    QVERIFY(!o.audio);
    QCOMPARE(o.warnings.size(), 1);
    QVERIFY2(o.warnings.first().contains(u"--wallpaper-audio \"yes\""_s), qPrintable(o.warnings.first()));
}

void TestPlayerWeb::options_nowPlayingBareIsTrue()
{
    QVERIFY(!parseWith({}).nowPlaying);

    // Last, and followed by another option, which still applies.
    Options o = parseWith({u"--wallpaper-system-nowplaying"_s});
    QVERIFY(o.error.isEmpty());
    QVERIFY(o.nowPlaying);
    o = parseWith({u"--wallpaper-system-nowplaying"_s, u"--wallpaper-volume"_s, u"40"_s});
    QVERIFY(o.nowPlaying);
    QCOMPARE(o.volume, 40);
    QVERIFY(o.warnings.isEmpty());

    QVERIFY(parseWith({u"--wallpaper-system-nowplaying"_s, u"true"_s}).nowPlaying);
    QVERIFY(parseWith({u"--wallpaper-system-nowplaying"_s, u"TRUE"_s}).nowPlaying);
    QVERIFY(parseWith({u"--wallpaper-system-nowplaying"_s, u"1"_s}).nowPlaying);
}

void TestPlayerWeb::options_nowPlayingFalse()
{
    for (const QString &value : {u"false"_s, u"False"_s, u"0"_s}) {
        const Options o = parseWith({u"--wallpaper-system-nowplaying"_s, value});
        QVERIFY2(!o.nowPlaying, qPrintable(value));
        QVERIFY(o.warnings.isEmpty());
    }
}

void TestPlayerWeb::options_spanList()
{
    QVERIFY(parseWith({}).span.isEmpty());

    // As the daemon launches a span wallpaper.
    const Options o = parseWith({u"--wallpaper-span"_s, u"DP-1,DP-3,DP-2"_s, u"--wallpaper-display"_s, u"span"_s,
                                 u"--wallpaper-geometry"_s, u"7040x1440"_s});
    QVERIFY2(o.error.isEmpty(), qPrintable(o.error));
    QCOMPARE(o.span, (QStringList{u"DP-1"_s, u"DP-3"_s, u"DP-2"_s}));
    QCOMPARE(o.geometry, QSize(7040, 1440));
    QVERIFY(o.warnings.isEmpty());

    // One name is a span of one output.
    QCOMPARE(parseWith({u"--wallpaper-span"_s, u"DP-1"_s}).span, QStringList{u"DP-1"_s});
}

void TestPlayerWeb::options_spanAllowsMissingOutput()
{
    const Options o = Options::parse(
        {u"--wallpaper-url"_s, u"/tmp/page/index.html"_s, u"--wallpaper-span"_s, u"DP-1,DP-2"_s});
    QVERIFY2(o.error.isEmpty(), qPrintable(o.error));
    QVERIFY(o.output.isEmpty());
    QCOMPARE(o.span, (QStringList{u"DP-1"_s, u"DP-2"_s}));

    // Without a span the output is still required.
    QCOMPARE(Options::parse({u"--wallpaper-url"_s, u"/tmp/page/index.html"_s}).error,
             u"missing --wallpaper-output and --wallpaper-display"_s);
}

void TestPlayerWeb::options_spanEmptyNameIsError()
{
    for (const QString &value : {u"DP-1,,DP-2"_s, u"DP-1,DP-2,"_s, u",DP-1"_s, u"DP-1, ,DP-2"_s, u" "_s}) {
        const Options o = parseWith({u"--wallpaper-span"_s, value});
        QCOMPARE(o.error,
                 u"invalid --wallpaper-span \"%1\", expected output names separated by commas"_s.arg(value));
        QVERIFY(o.span.isEmpty());
    }

    // No value: last, or followed by another option.
    QCOMPARE(parseWith({u"--wallpaper-span"_s}).error,
             u"invalid --wallpaper-span \"\", expected output names separated by commas"_s);
    QVERIFY(!parseWith({u"--wallpaper-span"_s, u"--wallpaper-volume"_s, u"40"_s}).error.isEmpty());
}

void TestPlayerWeb::options_spanRepeatedNameIsError()
{
    const Options o = parseWith({u"--wallpaper-span"_s, u"DP-1,DP-2,DP-1"_s});
    QVERIFY2(o.error.startsWith(u"invalid --wallpaper-span \"DP-1,DP-2,DP-1\""_s), qPrintable(o.error));
    QVERIFY2(o.error.contains(u"\"DP-1\""_s), qPrintable(o.error));
    QVERIFY(o.span.isEmpty());

    // Repeated once trimmed.
    QVERIFY(!parseWith({u"--wallpaper-span"_s, u"DP-1, DP-1"_s}).error.isEmpty());
}

void TestPlayerWeb::options_spanTrimsSpaces()
{
    const Options o = parseWith({u"--wallpaper-span"_s, u" DP-1 ,DP-3,\tDP-2 "_s});
    QVERIFY2(o.error.isEmpty(), qPrintable(o.error));
    QCOMPARE(o.span, (QStringList{u"DP-1"_s, u"DP-3"_s, u"DP-2"_s}));
}

void TestPlayerWeb::spanLayout_threeOutputsOneOffset()
{
    const SpanLayout layout = SpanLayout::fromOutputs(threeOutputs());
    QVERIFY(layout.isValid());
    QCOMPARE(layout.outputs().size(), 3);
    QCOMPARE(layout.outputs()[2].name, u"DP-2"_s);
    QCOMPARE(layout.unionRect(), QRect(0, 0, 7040, 1440));
    QCOMPARE(layout.pageSize(), QSize(7040, 1440));
    QCOMPARE(layout.renderScale(), 1.0);
    QCOMPARE(layout.textureSize(), QSize(7040, 1440));
    QCOMPARE(layout.indexOf(u"DP-3"_s), 1);
    QCOMPARE(layout.sourceRect(u"DP-1"_s), QRectF(0, 0, 2560, 1440));
    QCOMPARE(layout.sourceRect(u"DP-3"_s), QRectF(2560, 0, 2560, 1440));
    QCOMPARE(layout.sourceRect(u"DP-2"_s), QRectF(5120, 360, 1920, 1080));
}

void TestPlayerWeb::spanLayout_negativeOrigin()
{
    // An output left of the primary one starts at a negative x; the page starts at its left edge.
    const SpanLayout layout = SpanLayout::fromOutputs({
        {u"HDMI-A-1"_s, QRect(-1920, 0, 1920, 1080), 1.0},
        {u"DP-1"_s, QRect(0, 0, 2560, 1440), 1.0},
    });
    QVERIFY(layout.isValid());
    QCOMPARE(layout.unionRect(), QRect(-1920, 0, 4480, 1440));
    QCOMPARE(layout.pageSize(), QSize(4480, 1440));
    QCOMPARE(layout.sourceRect(u"HDMI-A-1"_s), QRectF(0, 0, 1920, 1080));
    QCOMPARE(layout.sourceRect(u"DP-1"_s), QRectF(1920, 0, 2560, 1440));
    QCOMPARE(layout.toPage(u"HDMI-A-1"_s, QPointF(5, 6)), QPointF(5, 6));
    QCOMPARE(layout.toPage(u"DP-1"_s, QPointF(5, 6)), QPointF(1925, 6));
}

void TestPlayerWeb::spanLayout_mixedDpr()
{
    // A 4K panel at scale 2 (1920x1080 logical) next to a 1440p at scale 1: the page renders at 2, so the 4K
    // panel gets a texel per device pixel and the 1440p a downscaled slice.
    const SpanLayout layout = SpanLayout::fromOutputs({
        {u"eDP-1"_s, QRect(0, 0, 1920, 1080), 2.0},
        {u"DP-1"_s, QRect(1920, 0, 2560, 1440), 1.0},
    });
    QCOMPARE(layout.pageSize(), QSize(4480, 1440));
    QCOMPARE(layout.renderScale(), 2.0);
    QCOMPARE(layout.textureSize(), layout.pageSize() * 2);
    QCOMPARE(layout.sourceRect(u"eDP-1"_s), QRectF(0, 0, 3840, 2160));
    QCOMPARE(layout.sourceRect(u"DP-1"_s), QRectF(3840, 0, 5120, 2880));
    // Mouse positions stay logical.
    QCOMPARE(layout.toPage(u"DP-1"_s, QPointF(10, 20)), QPointF(1930, 20));

    // A fractional ratio rounds the texture up, so the last row and column are not cut off.
    const SpanLayout fractional = SpanLayout::fromOutputs({{u"DP-1"_s, QRect(0, 0, 1001, 1001), 1.5}});
    QCOMPARE(fractional.textureSize(), QSize(1502, 1502));

    // Ratios below 1 do not shrink the page.
    QCOMPARE(SpanLayout::fromOutputs({{u"DP-1"_s, QRect(0, 0, 100, 100), 0.5}}).renderScale(), 1.0);
}

void TestPlayerWeb::spanLayout_toPageMapsOffsets()
{
    const SpanLayout layout = SpanLayout::fromOutputs(threeOutputs());
    QCOMPARE(layout.toPage(u"DP-1"_s, QPointF(10, 20)), QPointF(10, 20));
    QCOMPARE(layout.toPage(u"DP-3"_s, QPointF(10, 20)), QPointF(2570, 20));
    QCOMPARE(layout.toPage(u"DP-2"_s, QPointF(10, 20)), QPointF(5130, 380));
    QCOMPARE(layout.toPage(u"DP-2"_s, QPointF(0.5, 0.25)), QPointF(5120.5, 360.25));
}

void TestPlayerWeb::spanLayout_emptyIsInvalid()
{
    QVERIFY(!SpanLayout().isValid());
    const SpanLayout layout = SpanLayout::fromOutputs({});
    QVERIFY(!layout.isValid());
    QVERIFY(layout.outputs().isEmpty());
    QVERIFY(layout.pageSize().isEmpty());
    QVERIFY(!SpanLayout::fromOutputs({{u"DP-1"_s, QRect(), 1.0}}).isValid());
}

void TestPlayerWeb::spanLayout_unknownNameIsIdentity()
{
    const SpanLayout layout = SpanLayout::fromOutputs(threeOutputs());
    QCOMPARE(layout.indexOf(u"HDMI-A-1"_s), -1);
    QCOMPARE(layout.toPage(u"HDMI-A-1"_s, QPointF(10, 20)), QPointF(10, 20));
    QVERIFY(layout.sourceRect(u"HDMI-A-1"_s).isEmpty());
}

void TestPlayerWeb::fft_matchesNaiveDft()
{
    constexpr std::size_t n = 64;
    std::vector<std::complex<float>> data(n);
    std::uint32_t state = 12345;  // a small LCG, so the signal is the same on every run
    for (auto &x : data) {
        state = state * 1664525u + 1013904223u;
        x = static_cast<float>(state >> 8) / static_cast<float>(1u << 24) * 2.0f - 1.0f;
    }
    const std::vector<std::complex<float>> input = data;
    fft(data);

    for (std::size_t k = 0; k < n; ++k) {
        std::complex<double> expected;
        for (std::size_t j = 0; j < n; ++j) {
            const double angle = -2.0 * std::numbers::pi * static_cast<double>(k * j) / static_cast<double>(n);
            expected += std::complex<double>(input[j]) * std::polar(1.0, angle);
        }
        const double error = std::abs(std::complex<double>(data[k]) - expected);
        QVERIFY2(error < 1e-3, qPrintable(u"bin %1 off by %2"_s.arg(k).arg(error)));
    }
}

void TestPlayerWeb::spectrum_silenceIsZero()
{
    AudioSpectrum spectrum;
    const std::vector<float> silence(AudioSpectrum::BlockFrames * 2, 0.0f);
    for (float value : spectrum.magnitudes(silence, 2))
        QCOMPARE(value, 0.0f);
    for (int round = 0; round < 2; ++round) {
        for (float value : spectrum.analyze(silence, 2))
            QCOMPARE(value, 0.0f);
    }
}

void TestPlayerWeb::spectrum_fullScaleSineAtItsBinAndTheNext()
{
    // The worked-out value is upstream's sqrt(4800) / 8 but for the cos(pi * 20 / 4096) of the interleaving.
    const double expected = toneValue(1.0);
    QVERIFY(std::abs(expected - std::sqrt(4800.0) / 8.0) < 0.01);

    AudioSpectrum spectrum;
    const AudioSpectrum::Frame frame = spectrum.analyze(tone(toneFrequency, 1.0f), 2);
    for (std::size_t index : {toneBin, toneBin + 1}) {
        QVERIFY2(std::abs(frame[index] - expected) < 0.03 * expected,
                 qPrintable(u"index %1: %2, expected %3"_s.arg(index).arg(frame[index]).arg(expected)));
    }
    QVERIFY2(frame[60] < 0.2f, qPrintable(QString::number(frame[60])));
    QVERIFY2(frame[toneBin - 1] < 0.2f, qPrintable(QString::number(frame[toneBin - 1])));
    QVERIFY2(frame[toneBin + 2] < 0.2f, qPrintable(QString::number(frame[toneBin + 2])));
}

void TestPlayerWeb::spectrum_amplitudeScalesLinearly()
{
    const double expected = toneValue(0.1);
    AudioSpectrum spectrum;
    const AudioSpectrum::Frame frame = spectrum.analyze(tone(toneFrequency, 0.1f), 2);
    QVERIFY2(std::abs(frame[toneBin] - expected) < 0.03 * expected, qPrintable(QString::number(frame[toneBin])));
    QVERIFY2(std::abs(frame[toneBin + 1] - expected) < 0.03 * expected,
             qPrintable(QString::number(frame[toneBin + 1])));
}

void TestPlayerWeb::spectrum_dcIsAtIndexZero()
{
    // A constant c in both channels: X_0 = 4096 c and every other bin is 0, so vs[0] = 4096 c * sqrt(4800) / 4096
    // = c sqrt(4800). out[0] = vs[0] / 4, and the neighbour smoothing carries it into out[1] = (vs[0] + vs[1]) / 4
    // as upstream's does; nothing above.
    constexpr float offset = 0.5f;
    const double expected = offset * std::sqrt(static_cast<double>(AudioSpectrum::UpstreamLength)) / 4.0;
    AudioSpectrum spectrum;
    const AudioSpectrum::Frame frame = spectrum.analyze(tone(toneFrequency, 0.0f, 2, offset), 2);
    QVERIFY2(std::abs(frame[0] - expected) < 0.01 * expected, qPrintable(QString::number(frame[0])));
    QVERIFY2(std::abs(frame[1] - expected) < 0.01 * expected, qPrintable(QString::number(frame[1])));
    for (std::size_t index = 2; index < AudioSpectrum::Bands; ++index)
        QVERIFY2(frame[index] < 1e-3f, qPrintable(u"index %1: %2"_s.arg(index).arg(frame[index])));
}

void TestPlayerWeb::spectrum_averagesTwoFrames()
{
    AudioSpectrum spectrum;
    const std::vector<float> loud = tone(toneFrequency, 1.0f);
    const std::vector<float> silence(loud.size(), 0.0f);
    const float first = spectrum.analyze(loud, 2)[toneBin];

    // A silent frame after the tone: each bin is the mean of the two frames' magnitudes, so half.
    const float second = spectrum.analyze(silence, 2)[toneBin];
    QVERIFY2(near(second, first / 2.0f, 1e-4f * first), qPrintable(u"%1 then %2"_s.arg(first).arg(second)));

    // Two tone frames average to the tone itself.
    spectrum.analyze(loud, 2);
    QVERIFY(near(spectrum.analyze(loud, 2)[toneBin], first, 1e-4f * first));

    // reset forgets the previous frame: silence alone is zeros.
    spectrum.reset();
    for (float value : spectrum.analyze(silence, 2))
        QCOMPARE(value, 0.0f);
}

void TestPlayerWeb::spectrum_has128UncappedOutputs()
{
    static_assert(std::tuple_size_v<AudioSpectrum::Frame> == 128);
    AudioSpectrum spectrum;
    const AudioSpectrum::Frame frame = spectrum.analyze(tone(toneFrequency, 1.0f), 2);
    QCOMPARE(frame.size(), 128u);
    for (float value : frame)
        QVERIFY2(value >= 0.0f && std::isfinite(value), qPrintable(QString::number(value)));
    QVERIFY2(frame[toneBin] > 1.0f, qPrintable(QString::number(frame[toneBin])));
}

void TestPlayerWeb::spectrum_monoIsStereoWithEqualChannels()
{
    AudioSpectrum mono;
    AudioSpectrum stereo;
    AudioSpectrum surround;
    const std::vector<float> one = tone(toneFrequency, 0.7f, 1, 0.1f);
    const std::vector<float> two = tone(toneFrequency, 0.7f, 2, 0.1f);
    // A third channel is ignored.
    std::vector<float> three = tone(toneFrequency, 0.7f, 3, 0.1f);
    for (std::size_t i = 2; i < three.size(); i += 3)
        three[i] = 0.9f;
    QCOMPARE(mono.analyze(one, 1), stereo.analyze(two, 2));
    QCOMPARE(surround.analyze(three, 3), stereo.analyze(two, 2));
}

void TestPlayerWeb::spectrum_nonFiniteSamplesAreSilence()
{
    AudioSpectrum spectrum;
    std::vector<float> samples(AudioSpectrum::BlockFrames * 2, std::numeric_limits<float>::quiet_NaN());
    samples[10] = std::numeric_limits<float>::infinity();
    samples[11] = -std::numeric_limits<float>::infinity();
    for (float value : spectrum.analyze(samples, 2))
        QCOMPARE(value, 0.0f);
    // A short block and a bad channel count are silence too, not a crash.
    for (float value : spectrum.analyze(std::span(samples).first(3), 2))
        QCOMPARE(value, 0.0f);
    for (float value : spectrum.analyze(samples, 0))
        QCOMPARE(value, 0.0f);
}

QTEST_GUILESS_MAIN(TestPlayerWeb)

#include "tst_playerweb.moc"
