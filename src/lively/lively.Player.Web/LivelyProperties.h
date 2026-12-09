#pragma once

#include "Protocol.h"

#include <QByteArray>
#include <QJsonValue>
#include <QString>
#include <QStringList>

#include <variant>
#include <vector>

// Lively's LivelyProperties.json and lp_* commands on the player side: what to pass to the page's
// livelyPropertyListener(name, value).

// The keys of the top-level JSON object in file order (QJsonObject sorts them). Malformed input gives the
// keys read so far; a root that is not an object gives none.
QStringList topLevelKeys(const QByteArray &json);

// One livelyPropertyListener(name, value) call.
struct PropertyCall
{
    QString name;
    QJsonValue value;
};

// The "restore defaults" button (lp_button with IsDefault): the player reads the saved properties again,
// which the core has just reset, and hands every value to the page.
struct RestoreAll
{
};

// The calls that hand a page its saved properties after a load, in file order. Per control "type"
// (case-insensitive): slider gives a number, dropdown and scalerdropdown an integer, checkbox a bool, color
// and textbox a string, folderdropdown "folder/value" when that file exists under pageDir and null otherwise.
// Buttons, labels, unknown types and values of the wrong JSON type are skipped. Invalid JSON or a root that
// is not an object sets *error (when given) and returns no calls.
std::vector<PropertyCall> restoreCalls(const QByteArray &json, const QString &pageDir, QString *error);

// The call for an lp_* command, RestoreAll for the restore-defaults button, or an error text.
using CommandCall = std::variant<PropertyCall, RestoreAll, QString>;

CommandCall callForCommand(const Command &command);
