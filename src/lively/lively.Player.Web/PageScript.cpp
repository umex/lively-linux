#include "PageScript.h"

#include <QJsonDocument>

using namespace Qt::StringLiterals;

namespace {

bool isIdentifier(QLatin1StringView name)
{
    if (name.isEmpty())
        return false;
    for (qsizetype i = 0; i < name.size(); ++i) {
        const char c = name[i].toLatin1();
        const bool letter = (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || c == '_' || c == '$';
        const bool digit = c >= '0' && c <= '9';
        if (!letter && !(digit && i > 0))
            return false;
    }
    return true;
}

}  // namespace

QString pageCall(QLatin1StringView function, const QJsonArray &args)
{
    if (!isIdentifier(function))
        return {};
    // "[a,b]" without the brackets; an empty array gives "[]" and so no arguments.
    const QByteArray array = QJsonDocument(args).toJson(QJsonDocument::Compact);
    const QString arguments = QString::fromUtf8(array.mid(1, array.size() - 2));
    const QString name = function.toString();
    return u"(function(){if(typeof "_s + name + u"==='function')"_s + name + u'(' + arguments + u");})()"_s;
}
