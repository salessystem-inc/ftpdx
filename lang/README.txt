================================================================================
  FTPDX Language Pack Guide / 言語ファイル追加ガイド
================================================================================

FTPDX supports adding new languages simply by dropping or uploading a JSON file!
FTPDX は JSON 言語ファイルを配置またはアップロードするだけで簡単に他言語を追加できます。

[Method 1: Add directly inside FTPDX / アプリ内から追加（推奨）]
  1. Click the Globe language menu on the top-right menu bar.
  2. Click "Export Language Template (JSON)..." (or copy lang/en.json).
  3. Edit "code" (e.g. "ko", "zh-CN", "de", "fr") and "name" (e.g. "한국어", "简体中文"),
     and translate the values inside "strings".
  4. Click "Add Language File (JSON)..." in the Globe menu and choose your file.
     FTPDX saves it to %AppData%\FTPDX\lang\<code>.json and switches immediately!

[Method 2: Drop into lang folder / lang フォルダに直接配置]
  Copy your <code>.json file into either:
    - <FTPDX.exe folder>\lang\
    - %AppData%\FTPDX\lang\
  Then restart FTPDX or click "Reload Language List" in the Globe menu.

[Fallback Behavior / 未翻訳キーのフォールバック]
  Missing keys automatically fall back to English (en) and then Japanese (ja),
  so partial translations always work safely without crashes.
================================================================================
