#pragma once

#include <QJsonArray>
#include <QLatin1StringView>
#include <QString>

// JavaScript for QQuickWebEngineView::runJavaScript.
//
// pageCall("f"_L1, {"speed", 75}) gives (function(){if(typeof f==='function')f("speed",75);})(): the
// arguments are their JSON text, so strings stay escaped JS strings and numbers, booleans, null, arrays and
// objects keep their type. A page without the function ignores the call. The function name must be a plain
// identifier ([A-Za-z_$][A-Za-z0-9_$]*); otherwise the result is empty.
QString pageCall(QLatin1StringView function, const QJsonArray &args);
