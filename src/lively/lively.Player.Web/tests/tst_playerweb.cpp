// Unit tests of lively-player-web's Qt Core-only helpers (AudioSpectrum, Options, PageScript, LivelyProperties,
// Protocol).

#include "AudioSpectrum.h"
#include "LivelyProperties.h"
#include "Options.h"
#include "PageScript.h"
#include "Protocol.h"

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

// count samples of amplitude * sin(2 pi frequency t) at 48 kHz.
std::vector<float> sine(double frequency, float amplitude, std::size_t count = AudioSpectrum::FftSize)
{
    std::vector<float> samples(count);
    for (std::size_t i = 0; i < count; ++i) {
        const double t = static_cast<double>(i) / 48000.0;
        samples[i] = amplitude * static_cast<float>(std::sin(2.0 * std::numbers::pi * frequency * t));
    }
    return samples;
}

// Bin 21 of a 1024-point FFT at 48 kHz (21 * 46.875 Hz), which is Frame index 20.
constexpr double binFrequency = 984.375;
constexpr std::size_t binIndex = 20;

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

    void fft_matchesNaiveDft();
    void spectrum_fullScaleSineIsOneAtItsBin();
    void spectrum_amplitudeScalesLinearly();
    void spectrum_silenceIsZero();
    void spectrum_oppositeChannelsCancel();
    void spectrum_has128Outputs();
    void spectrum_nonFiniteSamplesAreSilence();
    void shape_clampsAndDecays();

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

void TestPlayerWeb::spectrum_fullScaleSineIsOneAtItsBin()
{
    const AudioSpectrum spectrum;
    const AudioSpectrum::Frame m = spectrum.magnitudes(sine(binFrequency, 1.0f));
    QVERIFY2(near(m[binIndex], 1.0f, 0.02f), qPrintable(QString::number(m[binIndex])));
    QVERIFY2(m[60] < 0.01f, qPrintable(QString::number(m[60])));
    QVERIFY2(m[0] < 0.01f, qPrintable(QString::number(m[0])));
}

void TestPlayerWeb::spectrum_amplitudeScalesLinearly()
{
    const AudioSpectrum spectrum;
    const AudioSpectrum::Frame m = spectrum.magnitudes(sine(binFrequency, 0.1f));
    QVERIFY2(near(m[binIndex], 0.1f, 0.002f), qPrintable(QString::number(m[binIndex])));
}

void TestPlayerWeb::spectrum_silenceIsZero()
{
    AudioSpectrum spectrum;
    const std::vector<float> silence(AudioSpectrum::FftSize * 2, 0.0f);
    for (float value : spectrum.magnitudes(std::span(silence).first(AudioSpectrum::FftSize)))
        QCOMPARE(value, 0.0f);
    for (float value : spectrum.analyze(silence, 2))
        QCOMPARE(value, 0.0f);
}

void TestPlayerWeb::spectrum_oppositeChannelsCancel()
{
    const std::vector<float> left = sine(binFrequency, 0.8f);
    std::vector<float> stereo(left.size() * 2);
    for (std::size_t i = 0; i < left.size(); ++i) {
        stereo[2 * i] = left[i];
        stereo[2 * i + 1] = -left[i];
    }
    AudioSpectrum spectrum;
    for (float value : spectrum.analyze(stereo, 2))
        QCOMPARE(value, 0.0f);
}

void TestPlayerWeb::spectrum_has128Outputs()
{
    static_assert(std::tuple_size_v<AudioSpectrum::Frame> == 128);
    AudioSpectrum spectrum;
    const std::vector<float> loud = sine(binFrequency, 1.0f);
    for (int round = 0; round < 3; ++round) {
        const AudioSpectrum::Frame frame = spectrum.analyze(loud, 1);
        QCOMPARE(frame.size(), 128u);
        for (float value : frame)
            QVERIFY2(value >= 0.0f && value <= 1.0f, qPrintable(QString::number(value)));
        QCOMPARE(frame[binIndex], 1.0f);
    }

    // A drop to silence decays, and reset forgets the previous frame.
    const std::vector<float> silence(AudioSpectrum::FftSize, 0.0f);
    QVERIFY(near(spectrum.analyze(silence, 1)[binIndex], 0.7f, 1e-6f));
    spectrum.reset();
    QCOMPARE(spectrum.analyze(silence, 1)[binIndex], 0.0f);
}

void TestPlayerWeb::spectrum_nonFiniteSamplesAreSilence()
{
    AudioSpectrum spectrum;
    std::vector<float> samples(AudioSpectrum::FftSize * 2, std::numeric_limits<float>::quiet_NaN());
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

void TestPlayerWeb::shape_clampsAndDecays()
{
    const AudioTuning tuning;
    QCOMPARE(tuning.gain, 2.0f);
    QCOMPARE(tuning.exponent, 0.5f);
    QCOMPARE(tuning.decay, 0.7f);

    QCOMPARE(AudioSpectrum::shape(1.0f, 0.0f, tuning), 1.0f);  // sqrt(2) is clamped
    QVERIFY(near(AudioSpectrum::shape(0.25f, 0.0f, tuning), std::sqrt(0.5f), 1e-5f));
    QVERIFY(near(AudioSpectrum::shape(0.0f, 1.0f, tuning), 0.7f, 1e-6f));  // a drop decays
    QVERIFY(near(AudioSpectrum::shape(0.25f, 0.1f, tuning), std::sqrt(0.5f), 1e-5f));  // a rise is immediate
    QVERIFY(near(AudioSpectrum::shape(0.125f, 1.0f, tuning), 0.7f + 0.5f * 0.3f, 1e-5f));

    QCOMPARE(AudioSpectrum::shape(-1.0f, 0.0f, tuning), 0.0f);
    QCOMPARE(AudioSpectrum::shape(std::numeric_limits<float>::quiet_NaN(), 0.0f, tuning), 0.0f);
    QCOMPARE(AudioSpectrum::shape(0.0f, std::numeric_limits<float>::quiet_NaN(), tuning), 0.0f);
}

QTEST_GUILESS_MAIN(TestPlayerWeb)

#include "tst_playerweb.moc"
