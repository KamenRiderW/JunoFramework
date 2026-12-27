package com.junoframework.sdk;

import android.content.Context;

/**
 * 按名字取资源（getIdentifier），不用生成的 R 类：这样 Java 能脱离 Gradle 单独用 javac 检查（Unity 菜单"检查/SDK 的 Java 代码"）。
 * 渠道 SDK 常这样写（它们常以 jar + 资源的形式发出来）。资源名都以 junoframework_sdk_ 开头，免得和游戏、别的库撞。
 */
final class Res {
    private Res() {
    }

    static String string(Context context, String name) {
        int id = context.getResources().getIdentifier(name, "string", context.getPackageName());
        return id != 0 ? context.getString(id) : name;
    }
}
