#include "LivelyProperties.h"

#include <QDir>
#include <QFileInfo>
#include <QJsonArray>
#include <QJsonDocument>
#include <QJsonObject>
#include <QJsonParseError>
#include <QSet>

#include <cmath>
#include <limits>
#include <optional>

using namespace Qt::StringLiterals;

namespace {

bool isJsonSpace(char c)
{
    return c == ' ' || c == '\t' || c == '\n' || c == '\r';
}

// The string literal starting at json[begin] == '"'; returns the index after its closing quote, or -1 when
// it is unterminated.
qsizetype skipString(const QByteArray &json, qsizetype begin)
{
    for (qsizetype i = begin + 1; i < json.size(); ++i) {
        if (json[i] == '\\')
            ++i;
        else if (json[i] == '"')
            return i + 1;
    }
    return -1;
}

// Decodes a JSON string literal (quotes included) with the JSON parser, which handles every escape.
std::optional<QString> decodeString(QByteArrayView literal)
{
    const QJsonDocument document = QJsonDocument::fromJson("[" + literal.toByteArray() + "]");
    const QJsonValue value = document.array().at(0);
    if (!value.isString())
        return std::nullopt;
    return value.toString();
}

// A whole number that fits an int.
std::optional<int> wholeInt(const QJsonValue &value)
{
    if (!value.isDouble())
        return std::nullopt;
    const double number = value.toDouble();
    if (number != std::floor(number) || number < std::numeric_limits<int>::min()
        || number > std::numeric_limits<int>::max())
        return std::nullopt;
    return int(number);
}

QString folderFile(const QJsonObject &control, const QString &pageDir, bool *ok)
{
    *ok = false;
    const QJsonValue value = control.value("value"_L1);
    const QJsonValue folder = control.value("folder"_L1);
    if (!value.isString() || !folder.isString())
        return {};
    *ok = true;
    const QString file = value.toString();
    if (file.isEmpty())
        return {};
    QString dir = folder.toString();
    dir.replace(u'\\', u'/');
    while (dir.endsWith(u'/'))
        dir.chop(1);
    const QString relative = dir.isEmpty() ? file : dir + u'/' + file;
    return QFileInfo(QDir(pageDir).filePath(relative)).isFile() ? relative : QString();
}

// The value a saved control hands the page, or nothing to skip the control.
std::optional<QJsonValue> restoredValue(const QJsonObject &control, const QString &pageDir)
{
    const QString type = control.value("type"_L1).toString().toLower();
    const QJsonValue value = control.value("value"_L1);
    if (type == "slider"_L1)
        return value.isDouble() ? std::optional<QJsonValue>(value.toDouble()) : std::nullopt;
    if (type == "dropdown"_L1 || type == "scalerdropdown"_L1) {
        const auto index = wholeInt(value);
        return index ? std::optional<QJsonValue>(*index) : std::nullopt;
    }
    if (type == "checkbox"_L1)
        return value.isBool() ? std::optional<QJsonValue>(value) : std::nullopt;
    if (type == "color"_L1 || type == "textbox"_L1)
        return value.isString() ? std::optional<QJsonValue>(value) : std::nullopt;
    if (type == "folderdropdown"_L1) {
        bool ok = false;
        const QString file = folderFile(control, pageDir, &ok);
        if (!ok)
            return std::nullopt;
        return file.isEmpty() ? QJsonValue(QJsonValue::Null) : QJsonValue(file);
    }
    return std::nullopt;  // button, label, unknown
}

QString fieldError(const Command &command, QLatin1StringView field, QLatin1StringView expected)
{
    return messageTypeName(command.type) + u": \""_s + field + u"\" must be "_s + expected;
}

}  // namespace

QStringList topLevelKeys(const QByteArray &json)
{
    QStringList keys;
    int depth = 0;
    bool started = false;
    for (qsizetype i = 0; i < json.size(); ++i) {
        const char c = json[i];
        if (isJsonSpace(c))
            continue;
        if (!started) {
            // A UTF-8 byte order mark is not JSON, but tolerate it like most readers.
            if (json.mid(i, 3) == "\xEF\xBB\xBF") {
                i += 2;
                continue;
            }
            if (c != '{')
                return keys;
            started = true;
        }
        if (c == '{' || c == '[') {
            ++depth;
        } else if (c == '}' || c == ']') {
            if (--depth <= 0)
                return keys;
        } else if (c == '"') {
            const qsizetype end = skipString(json, i);
            if (end < 0)
                return keys;
            if (depth == 1) {
                qsizetype next = end;
                while (next < json.size() && isJsonSpace(json[next]))
                    ++next;
                if (next < json.size() && json[next] == ':') {
                    const auto key = decodeString(QByteArrayView(json).sliced(i, end - i));
                    if (!key)
                        return keys;
                    keys.append(*key);
                }
            }
            i = end - 1;
        }
    }
    return keys;
}

std::vector<PropertyCall> restoreCalls(const QByteArray &json, const QString &pageDir, QString *error)
{
    QJsonParseError parseError;
    const QJsonDocument document = QJsonDocument::fromJson(json, &parseError);
    if (parseError.error != QJsonParseError::NoError) {
        if (error) {
            const QByteArray before = json.left(parseError.offset);
            const qsizetype line = before.count('\n') + 1;
            const qsizetype column = parseError.offset - (before.lastIndexOf('\n') + 1) + 1;
            *error = u"line %1, column %2: %3"_s.arg(line).arg(column).arg(parseError.errorString());
        }
        return {};
    }
    if (!document.isObject()) {
        if (error)
            *error = u"the root is not a JSON object"_s;
        return {};
    }

    const QJsonObject object = document.object();
    QStringList order = topLevelKeys(json);
    order.removeDuplicates();
    const QStringList parsedKeys = object.keys();  // sorted
    if (QSet<QString>(order.begin(), order.end()) != QSet<QString>(parsedKeys.begin(), parsedKeys.end())
        || order.size() != parsedKeys.size())
        order = parsedKeys;

    std::vector<PropertyCall> calls;
    for (const QString &name : std::as_const(order)) {
        const QJsonValue control = object.value(name);
        if (!control.isObject())
            continue;
        if (auto value = restoredValue(control.toObject(), pageDir))
            calls.push_back({.name = name, .value = std::move(*value)});
    }
    if (error)
        error->clear();
    return calls;
}

CommandCall callForCommand(const Command &command)
{
    const QJsonValue value = command.fields.value("Value"_L1);
    const auto nameValue = command.fields.value("Name"_L1);

    if (command.type == MessageType::lp_button) {
        const QJsonValue isDefault = command.fields.value("IsDefault"_L1);
        if (!isDefault.isUndefined() && !isDefault.isNull() && !isDefault.isBool())
            return fieldError(command, "IsDefault"_L1, "a bool"_L1);
        if (isDefault.toBool())
            return RestoreAll{};
    }

    switch (command.type) {
    case MessageType::lp_slider:
    case MessageType::lp_textbox:
    case MessageType::lp_dropdown:
    case MessageType::lp_fdropdown:
    case MessageType::lp_button:
    case MessageType::lp_cpicker:
    case MessageType::lp_chekbox:
    case MessageType::lp_dropdown_scaler:
        break;
    default:
        return messageTypeName(command.type) + u" is not a property command"_s;
    }

    if (!nameValue.isString() || nameValue.toString().isEmpty())
        return fieldError(command, "Name"_L1, "a non-empty string"_L1);
    const QString name = nameValue.toString();

    switch (command.type) {
    case MessageType::lp_slider:
        if (!value.isDouble())
            return fieldError(command, "Value"_L1, "a number"_L1);
        return PropertyCall{.name = name, .value = value.toDouble()};
    case MessageType::lp_dropdown:
    case MessageType::lp_dropdown_scaler:
        if (const auto index = wholeInt(value))
            return PropertyCall{.name = name, .value = *index};
        return fieldError(command, "Value"_L1, "an integer"_L1);
    case MessageType::lp_fdropdown:
        if (value.isUndefined() || value.isNull() || (value.isString() && value.toString().isEmpty()))
            return PropertyCall{.name = name, .value = QJsonValue(QJsonValue::Null)};
        if (!value.isString())
            return fieldError(command, "Value"_L1, "a string"_L1);
        return PropertyCall{.name = name, .value = value};
    case MessageType::lp_textbox:
    case MessageType::lp_cpicker:
        if (!value.isString())
            return fieldError(command, "Value"_L1, "a string"_L1);
        return PropertyCall{.name = name, .value = value};
    case MessageType::lp_chekbox:
        if (!value.isBool())
            return fieldError(command, "Value"_L1, "a bool"_L1);
        return PropertyCall{.name = name, .value = value};
    case MessageType::lp_button:
        return PropertyCall{.name = name, .value = true};
    default:
        return messageTypeName(command.type) + u" is not a property command"_s;
    }
}
