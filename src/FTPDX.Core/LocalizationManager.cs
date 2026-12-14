using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace FTPDX;

public class LanguageFileModel
{
    [JsonPropertyName("code")]
    public string Code { get; set; } = "";

    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("author")]
    public string Author { get; set; } = "";

    [JsonPropertyName("version")]
    public string Version { get; set; } = "";

    [JsonPropertyName("strings")]
    public Dictionary<string, string>? Strings { get; set; }
}

public record LanguagePackInfo(
    string Code,
    string DisplayName,
    string Author,
    bool IsBuiltIn,
    string? FilePath,
    int TranslatedKeyCount);

public record LanguageImportResult(
    LanguagePackInfo Pack,
    int TotalKeyCount,
    string SavedPath);

/// <summary>
/// 多言語ローカライズ管理クラス。
/// 組込の日本語(ja)・英語(en)に加え、実行フォルダ直下の lang\*.json および
/// %AppData%\FTPDX\lang\*.json を自動検出して任意の言語を動的追加可能。
/// </summary>
public static class LocalizationManager
{
    private const long MaxLanguageFileBytes = 2 * 1024 * 1024; // 2MB
    private const int MaxLanguageKeys = 2000;
    private static readonly Regex ValidCodeRegex = new(@"^[A-Za-z0-9][A-Za-z0-9_-]{0,31}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static readonly string AppLangDirectory = Path.Combine(AppContext.BaseDirectory, "lang");
    public static string UserLangDirectory => Path.Combine(
        PlatformServices.AppDataPaths.GetAppDataDirectory(),
        "lang");

    private static readonly Dictionary<string, string> BuiltInJa = new(StringComparer.Ordinal)
    {
        ["app.title"] = "FTPDX {0} — 軽量・高耐久 並列FTP/FTPSクライアント",
        ["app.about_title"] = "FTPDX バージョン情報",
        ["app.about_body"] = "FTPDX {0}\n軽量・高耐久 並列FTP/FTPSクライアント\n\nAuthor: salessystem-inc\nWebsite: https://ftpdx.jp/\nRepository: https://github.com/salessystem-inc/ftpdx\nLicense: MIT License",
        ["app.err_title"] = "FTPDX - エラー",
        ["app.err_unhandled"] = "予期せぬエラーを捕捉しました（アプリは継続します）:\n{0}",
        ["app.err_fatal"] = "致命的エラーが発生しました:\n{0}",
        ["menu.conn"] = "接続(&C)",
        ["menu.conn.connect"] = "サーバーへ接続",
        ["menu.conn.disconnect"] = "切断",
        ["menu.conn.search_bm"] = "ブックマークを前方一致検索 (Ctrl+B)",
        ["menu.conn.save_bm"] = "現在の設定をブックマーク保存",
        ["menu.conn.del_bm"] = "選択中のブックマークを削除",
        ["menu.conn.migrate"] = "設定の移行 (FFFTP互換 INI)",
        ["menu.conn.import_ini"] = "INIファイルからインポート (FFFTP / FTPDX)...",
        ["menu.conn.export_ini"] = "INIファイルへエクスポート (FFFTP互換)...",
        ["menu.conn.exit"] = "終了(&X)",
        ["menu.cmd"] = "コマンド(&M)",
        ["menu.cmd.upload"] = "アップロード (左→右)",
        ["menu.cmd.download"] = "ダウンロード (右→左)",
        ["menu.cmd.cancel"] = "転送を中断",
        ["menu.cmd.retry"] = "失敗ファイルを一括再試行",
        ["menu.cmd.mkdir"] = "リモートに新規フォルダ作成",
        ["menu.view"] = "表示(&V)",
        ["menu.view.refresh_all"] = "すべて最新に更新 (F5)",
        ["menu.view.open_explorer"] = "ローカルフォルダをエクスプローラーで開く",
        ["menu.view.theme_light"] = "ライトモード",
        ["menu.view.theme_dark"] = "ダークモード",
        ["menu.view.clear_log"] = "転送ログを消去",
        ["menu.help"] = "ヘルプ(&H)",
        ["menu.help.guide"] = "ショートカット・基本操作ガイド",
        ["menu.help.about"] = "バージョン情報 (FTPDX {0})",
        ["theme.light_tip"] = "ライトモードに切替（太陽）",
        ["theme.dark_tip"] = "ダークモードに切替（月）",
        ["lang.menu_tip"] = "表示言語の切替・言語ファイル(JSON)の追加",
        ["lang.add_file"] = "言語ファイルを追加 (JSON)...",
        ["lang.export_template"] = "言語テンプレートを出力 (JSON)...",
        ["lang.open_folder"] = "言語フォルダを開く",
        ["lang.reload"] = "言語リストを再読込",
        ["bar.bookmark"] = "ブックマーク:",
        ["bar.bookmark_search_ph"] = "前方一致検索 (Ctrl+B)",
        ["bar.save"] = "保存",
        ["bar.delete"] = "削除",
        ["bar.import_ini"] = "INI読込",
        ["bar.export_ini"] = "INI出力",
        ["bar.host"] = "Host:",
        ["bar.host_ph"] = "ftp.example.com",
        ["bar.port"] = "Port:",
        ["bar.user"] = "User:",
        ["bar.user_ph"] = "ユーザー名",
        ["bar.pass"] = "Pass:",
        ["bar.pass_ph"] = "パスワード",
        ["bar.pass_show"] = "表示",
        ["bar.pass_hide"] = "隠す",
        ["bar.encryption"] = "暗号化:",
        ["bar.enc_auto"] = "自動 (推奨)",
        ["bar.enc_plain"] = "FTP (平文)",
        ["bar.enc_ftpes"] = "FTPS (Explicit)",
        ["bar.enc_ftpis"] = "FTPS (Implicit)",
        ["menu.conn.sftp_known_hosts"] = "SSH ホスト鍵の管理(&K)...",
        ["bar.enc_sftp"] = "SFTP (SSH)",
        ["bar.enc_webdav_https"] = "WebDAV (HTTPS)",
        ["bar.enc_webdav_http"] = "WebDAV (HTTP)",
        ["bar.enc_s3"] = "Amazon S3 / 互換",
        ["bar.host_sftp_ph"] = "sftp.example.com",
        ["bar.host_webdav_ph"] = "dav.example.com",
        ["bar.host_s3"] = "エンドポイント:",
        ["bar.host_s3_ph"] = "s3.ap-northeast-1.amazonaws.com",
        ["bar.user_s3"] = "Access Key:",
        ["bar.user_s3_ph"] = "AKIA...",
        ["bar.pass_s3"] = "Secret Key:",
        ["bar.pass_s3_ph"] = "シークレットキー",
        ["bar.pass_sftp"] = "パス/鍵パス:",
        ["bar.pass_sftp_ph"] = "パスワードまたは鍵パスフレーズ",
        ["bar.allow_sftp_hostkey"] = "未知のSSH鍵も許可",
        ["proto.sftp_key_label"] = "SFTP秘密鍵:",
        ["proto.sftp_key_ph"] = "任意 (OpenSSH / PEM 秘密鍵ファイル)",
        ["proto.sftp_key_browse"] = "参照...",
        ["proto.sftp_key_clear"] = "クリア",
        ["proto.sftp_known_hosts"] = "SSH鍵管理...",
        ["proto.sftp_key_browse_title"] = "SFTP 秘密鍵ファイルを選択",
        ["proto.sftp_key_filter"] = "秘密鍵ファイル (*.pem;*.key;id_*;*.ppk)|*.pem;*.key;id_*;*.ppk|すべてのファイル (*.*)|*.*",
        ["proto.webdav_base_label"] = "WebDAVベースパス:",
        ["proto.webdav_base_ph"] = "/ または /remote.php/dav/files/user",
        ["proto.webdav_hint"] = "(Nextcloud / ownCloud 等はベースパスを指定)",
        ["proto.s3_bucket_label"] = "バケット:",
        ["proto.s3_bucket_ph"] = "空欄で全バケット一覧",
        ["proto.s3_region_label"] = "リージョン:",
        ["proto.s3_path_style"] = "Path-Style (MinIO/R2等)",
        ["proto.s3_use_http"] = "HTTP",
        ["proto.s3_token_label"] = "Token:",
        ["proto.s3_token_ph"] = "任意 (STS一時トークン)",
        ["msg.s3_creds_required"] = "Amazon S3 接続には Access Key と Secret Key を入力してください。",
        ["s3.unsupported_keys_skipped_log"] = "[警告] {0} で未対応・属性取得不可の項目 {1} 件を一覧から除外しました: {2} ({3})",
        ["s3.unsupported_keys_skipped_status"] = "⚠ 未対応・属性取得不可の項目 {0} 件を除外: {1}",
        ["sftp.hostkey_confirm_title"] = "SSH ホスト鍵の確認",
        ["sftp.hostkey_confirm_body"] = "初めての SFTP サーバーへ接続しようとしています。\n\nホスト: {0}:{1}\nアルゴリズム: {2}\nSHA-256 フィンガープリント:\n  {3}\n\nこのホスト鍵を信頼して保存し、接続を続行しますか？",
        ["sftp.known_hosts_title"] = "信頼済み SSH ホスト鍵の管理",
        ["sftp.known_hosts_desc"] = "FTPDX が信頼済みとして記録している SFTP サーバーのホスト鍵一覧です。サーバー再構築等で鍵が変更された場合は、対象エントリを削除してから再接続してください。",
        ["sftp.col_host"] = "ホスト",
        ["sftp.col_port"] = "ポート",
        ["sftp.col_algo"] = "アルゴリズム",
        ["sftp.col_fp"] = "SHA-256 フィンガープリント",
        ["sftp.known_hosts_remove"] = "選択した鍵を削除",
        ["sftp.known_hosts_remove_confirm"] = "ホスト鍵 ({0}:{1}) を信頼済み一覧から削除しますか？",
        ["bar.allow_cert"] = "自己証明書許可",
        ["bar.connect"] = "接続",
        ["bar.disconnect"] = "切断",
        ["conn.disconnected"] = "● 未接続",
        ["conn.connecting"] = "● 接続/再接続中...",
        ["conn.connected"] = "● 接続中 (Keep-Alive)",
        ["conn.ssl_disconnected"] = "未接続",
        ["conn.ssl_connecting"] = "接続/再接続中...",
        ["conn.ssl_connected"] = "接続中 (Keep-Alive)",
        ["conn.ssl_host"] = "ホスト: {0}",
        ["action.upload"] = "↑ アップロード (左→右)",
        ["action.download"] = "↓ ダウンロード (右→左)",
        ["action.download_filtered"] = "↓ 抽出DL [{0}] (右→左)",
        ["action.cancel"] = "■ 中断",
        ["action.filter_check"] = "特定フォルダのみ抽出:",
        ["action.filter_ph"] = "例: data/images",
        ["action.workers"] = "並列数:",
        ["action.skip_same_size"] = "同サイズをスキップ",
        ["pane.local_title"] = "ローカル (PC)",
        ["pane.local_sub"] = "— 送信元 / 保存先 (フォルダD&Dで指定可)",
        ["pane.remote_title"] = "ホスト (リモート)",
        ["pane.remote_sub"] = "— チェックしてDL（右→左） / D&Dで即UP",
        ["pane.up"] = "↑ 上へ",
        ["pane.browse"] = "参照...",
        ["pane.refresh"] = "↻ 更新",
        ["pane.select_all"] = "全選択",
        ["pane.clear_selection"] = "選択解除",
        ["ctx.clear_selection"] = "選択をすべて解除 (Esc)",
        ["ctx.local.delete"] = "削除（ゴミ箱へ移動）... (Delete)",
        ["msg.local_delete_title"] = "ローカル削除の確認（ゴミ箱へ移動）",
        ["msg.local_delete_confirm_single"] = "ローカルPCからこのファイルを削除します（ゴミ箱に移動します）がよろしいですか？\n\n{0}",
        ["msg.local_delete_confirm_multi"] = "ローカルPCから選択した {0} 件を削除します（ゴミ箱に移動します）がよろしいですか？\n\n{1}",
        ["msg.local_delete_failed"] = "ゴミ箱への移動に失敗しました:\n{0}",
        ["msg.local_delete_partial"] = "{0} 件をゴミ箱へ移動しました（失敗: {1} 件）:\n{2}",
        ["pane.new_folder"] = "+ フォルダ",
        ["pane.remote_search_ph"] = "表示絞り込み...",
        ["col.name"] = "名前",
        ["col.size"] = "サイズ",
        ["col.modified"] = "更新日時",
        ["col.type"] = "種類",
        ["col.permissions"] = "属性",
        ["ctx.remote.chmod"] = "属性変更 (CHMOD)...",
        ["chmod.title"] = "パーミッション（属性）の変更 (CHMOD)",
        ["chmod.target_single"] = "対象: {0}",
        ["chmod.target_multi"] = "対象: 選択中の {0} 件",
        ["chmod.current"] = "現在の属性: {0}",
        ["chmod.unknown"] = "不明",
        ["chmod.mixed_or_unknown"] = "混在／不明（変更する値を明示入力してください）",
        ["chmod.unknown_enter_explicit"] = "不明（変更する値を明示入力してください）",
        ["chmod.common_basic_mixed_special"] = "{0}（基本属性共通・特殊権限混在）",
        ["chmod.confirm_remove_dir_exec_title"] = "フォルダの実行（検索）権限削除の確認",
        ["chmod.confirm_remove_dir_exec_body"] = "指定されたパーミッション ({0}) にはフォルダの実行／検索権限 (x) が一切含まれていません。\n\n対象フォルダ ({1} 件) へ適用すると、配下のファイルへ移動・アクセスできなくなる可能性があります。\nこのまま実行しますか？（安全な既定は「いいえ」）",
        ["chmod.owner"] = "所有者 (Owner)",
        ["chmod.group"] = "グループ (Group)",
        ["chmod.others"] = "その他 (Others)",
        ["chmod.read"] = "読取 (4)",
        ["chmod.write"] = "書込 (2)",
        ["chmod.exec"] = "実行 (1)",
        ["chmod.numeric_label"] = "数値指定 (000〜777 / 4桁で特殊権限):",
        ["chmod.presets_label"] = "プリセット:",
        ["chmod.change_special"] = "特殊権限も変更する（未チェック時は各対象の SetUID / SetGID / Sticky を保持）",
        ["chmod.setuid"] = "SetUID (4000)",
        ["chmod.setgid"] = "SetGID (2000)",
        ["chmod.sticky"] = "Sticky (1000)",
        ["chmod.skipped_symlinks_note"] = "\n（シンボリックリンク {0} 件は安全のため対象外としました）",
        ["chmod.only_symlinks"] = "選択された項目はすべてシンボリックリンクのため、安全のためパーミッション変更の対象外です。",
        ["chmod.recursive"] = "サブフォルダ内の項目（対応サーバーの隠しファイル含む）にも再帰的に適用する（シンボリックリンクは除外）",
        ["chmod.scope_all"] = "ファイル・フォルダ両方",
        ["chmod.scope_files"] = "ファイルのみ",
        ["chmod.scope_dirs"] = "フォルダのみ",
        ["chmod.invalid_mode"] = "パーミッションは 000〜777（または特殊権限付き 0000〜7777）の有効な 8 進数で入力してください。",
        ["chmod.special_conflict"] = "「特殊権限も変更する」がオフの状態で 4 桁の数値が入力されています。\n既存の特殊権限を保持する場合は 3 桁（例: 755）で入力し、特殊権限を変更する場合は「特殊権限も変更する」にチェックを入れてください。",
        ["chmod.err_type_mismatch"] = "種別が変更されたためパーミッション変更を中止しました（期待: {0}, 現在: {1}）",
        ["chmod.warn_hidden_unverified"] = "{0}: サーバーが LIST -a に対応していないため、隠しファイル・隠しフォルダ（ドット始まり）が再帰対象に含まれているか確認できませんでした。",
        ["chmod.warnings_note"] = "\n\n【注意事項（{0} 件）】\n{1}",
        ["chmod.not_supported"] = "現在接続中のプロトコル（WebDAV / Amazon S3 等）は UNIX パーミッション変更 (CHMOD) に対応していません。",
        ["chmod.done"] = "パーミッションを {0} ({1}) へ変更しました（成功: {2} 件）。",
        ["chmod.running"] = "パーミッション (CHMOD) を変更中... 「中断」ボタンで停止できます",
        ["chmod.canceled"] = "パーミッション変更を中断しました（適用済み: {0} 件 / 結果未確認: {1} 件 / 失敗: {2} 件 / 確認済み未処理: {3} 件）。",
        ["chmod.unscanned_dirs_note"] = "\n（未走査フォルダ: {0} 件 — 配下に未処理の項目が残っている可能性があります）",
        ["chmod.uncertain_note"] = "\n\n【結果未確認（送信済みの可能性あり: {0} 件）】\n以下の項目は変更要求の送信後に応答確認を中断したため、サーバー側で既に適用されている可能性があります。一覧を更新して属性を確認してください:\n{1}",
        ["chmod.partial"] = "パーミッション変更が完了しました（成功: {0} 件 / 失敗: {1} 件）:\n{2}",
        ["chmod.failed"] = "パーミッションの変更に失敗しました:\n{0}",
        ["type.parent"] = "親フォルダ",
        ["type.folder"] = "フォルダ",
        ["type.file"] = "ファイル",
        ["summary.count"] = "フォルダ: {0:N0} / ファイル: {1:N0}",
        ["summary.count_checked"] = "フォルダ: {0:N0} / ファイル: {1:N0}  (チェック: {2:N0})",
        ["summary.not_connected"] = "未接続",
        ["bm.count"] = "({0:N0}件)",
        ["bm.count_filtered"] = "({0:N0}/{1:N0}件)",
        ["status.ready"] = "準備完了 — サーバーへ接続してください（左: ローカル / 右: ホスト）",
        ["status.canceling"] = "中断処理中... 進行中の通信を安全に停止しています",
        ["status.scanning"] = "リモートフォルダをスキャン中... 検出済み: {0:N0} ファイル | 探索位置: {1}",
        ["status.progress"] = "進捗: {0:N0} / {1:N0}  (成功: {2:N0}, スキップ: {3:N0}, 失敗: {4:N0}) | 転送量: {5}{6}",
        ["status.speed"] = " | 速度: {0}/s",
        ["status.local_dnd"] = "ローカルフォルダを指定しました (DL先 / UP元): {0}",
        ["status.remote_dnd_ready"] = "ドロップして現在のリモートフォルダへアップロード: {0}",
        ["log.elevated_dnd_hint"] = "[案内] 管理者権限で起動中のため、通常権限のエクスプローラーからのドラッグ＆ドロップが Windows の仕様 (UIPI) で制限される場合があります。通常権限で起動するとエクスプローラーからの D&D アップロードが利用できます。",
        ["status.hint"] = "Ctrl+B: ブックマーク検索 | F5: 更新 | Esc: 選択解除 | BackSpace: 親フォルダ | Delete: 削除 | 左D&D: フォルダ指定 | 右D&D: 即UP",
        ["tab.log"] = "転送ログ",
        ["tab.failed"] = "失敗リスト ({0})",
        ["btn.clear_log"] = "ログ消去",
        ["btn.retry_failed"] = "失敗ファイルを一括再試行",
        ["col.fail_dir"] = "方向",
        ["col.fail_path"] = "リモートパス",
        ["col.fail_err"] = "エラー内容",
        ["col.fail_time"] = "時刻",
        ["ctx.local.upload"] = "チェック項目をアップロード (左→右)",
        ["ctx.local.explorer"] = "エクスプローラーで開く",
        ["ctx.local.mkdir"] = "新規ローカルフォルダ作成",
        ["ctx.refresh"] = "最新に更新 (F5)",
        ["ctx.remote.download"] = "チェック項目をダウンロード (右→左)",
        ["ctx.remote.mkdir"] = "新規リモートフォルダ作成",
        ["ctx.remote.rename"] = "名前の変更",
        ["ctx.remote.delete"] = "削除... (Delete)",
        ["ctx.remote.copy_path"] = "リモートパスをコピー",
        ["tip.filter_check"] = "ON: 指定した名前のフォルダ（例: data/images）配下だけを複数フォルダから一括抽出DLします。\nOFF: FFFTP同様にチェックしたファイル・フォルダをそのまま全件DLします。",
        ["tip.filter_text"] = "抽出対象フォルダ名。/（半角スラッシュ）などファイル名に使えない記号で複数指定可（例: data/images/logs）。",
        ["tip.workers"] = "同時接続ワーカー数（推奨: 4〜6）。サーバー制限に応じて調整してください。",
        ["tip.skip_same"] = "ローカルに同名かつ同サイズのファイルが既にある場合はダウンロードをスキップします（レジューム対応）。",
        ["tip.toggle_pass"] = "パスワードの表示／非表示を切替",
        ["tip.bm_search"] = "ブックマーク名またはホスト名を前方一致で絞り込みます。Enterで先頭候補を選択、↓キーでプルダウン展開、Escで解除（Ctrl+Bでフォーカス）。",
        ["tip.bm_combo"] = "接続先ブックマークを選択します。直接入力でも前方一致サジェストが動作します。",
        ["tip.bm_save"] = "現在の接続・抽出設定をブックマークへ保存（パスワードはWindows DPAPIで暗号化）",
        ["tip.import_ini"] = "FFFTP（設定をファイルに保存）または FTPDX の INI ファイルからホスト設定を一括移行します。",
        ["tip.export_ini"] = "現在のブックマーク一覧を FFFTP 互換の INI ファイルとして保存します（別PCやFFFTPへの移行用）。",
        ["tip.encryption"] = "通常は「自動 (推奨)」で問題ありません。Implicit FTPS 選択時は標準ポート 990 を自動提案します。",
        ["tip.local_path"] = "ローカルフォルダのパスです。エクスプローラーからフォルダをドラッグ＆ドロップして指定することもできます。",
        ["tip.local_list"] = "ローカルファイル一覧です。エクスプローラーからフォルダをドラッグ＆ドロップすると、そのフォルダがダウンロード先・アップロード元になります。",
        ["common.ok"] = "OK",
        ["common.cancel"] = "キャンセル",
        ["common.close"] = "閉じる",
        ["common.skip"] = "スキップ",
        ["msg.close_confirm_title"] = "FTPDX - 終了確認",
        ["msg.close_confirm"] = "現在ファイル転送中です。中断してアプリを終了しますか？",
        ["msg.host_required"] = "ホスト名を入力してください。",
        ["msg.connect_err_title"] = "FTPDX - 接続エラー",
        ["msg.connect_err"] = "接続できませんでした:\n{0}",
        ["msg.auto_plaintext_fallback_title"] = "平文 FTP への切替確認（セキュリティ警告）",
        ["msg.auto_plaintext_fallback_body"] = "暗号化接続 ({0}) に失敗しました。\n\n対象: {1}:{2}\n理由: {3}\n\n平文 FTP（非暗号化）へ切り替えて再試行すると、ユーザー名・パスワードやファイル内容が暗号化されずに送信されます。\n平文 FTP への切替を許可して接続を続行しますか？（安全な既定は「いいえ」）",
        ["msg.transfer_busy"] = "現在別の転送が実行中です。完了または中断後に実行してください。",
        ["msg.connect_first"] = "先にサーバーへ接続してください。",
        ["msg.upload_select_first"] = "左側（ローカル）でアップロードしたいファイルまたはフォルダにチェックを入れてください。",
        ["msg.label_download"] = "ダウンロード",
        ["msg.label_upload"] = "アップロード",
        ["msg.label_retry"] = "再試行",
        ["msg.transfer_canceled"] = "{0}を中断しました (完了: {1:N0}, スキップ: {2:N0}, 失敗: {3:N0} / 経過: {4})",
        ["msg.transfer_canceled_remaining"] = "{0}中断: 成功 {1:N0} / スキップ {2:N0} / 失敗 {3:N0} / 未完了(再試行可) {4:N0} (経過 {5})",
        ["msg.transfer_auth_stopped"] = "{0}を停止しました: 認証エラー(530) (失敗: {1:N0})",
        ["msg.transfer_zero"] = "{0}完了: 対象ファイルは 0 件でした (所要時間: {1})",
        ["msg.transfer_done"] = "{0}完了: 成功 {1:N0} / スキップ {2:N0} / 失敗 {3:N0} (所要時間: {4})",
        ["msg.transfer_err"] = "転送エラー: {0}",
        ["msg.upload_err"] = "アップロードエラー: {0}",
        ["msg.retry_err"] = "再試行エラー: {0}",
        ["msg.mkdir_local_title"] = "新規ローカルフォルダ",
        ["msg.mkdir_local_prompt"] = "作成するフォルダ名を入力してください:",
        ["msg.mkdir_remote_title"] = "新規リモートフォルダ",
        ["msg.mkdir_remote_prompt"] = "作成先: {0}\nフォルダ名を入力してください:",
        ["msg.name_invalid_slash"] = "名前にスラッシュまたはバックスラッシュは使用できません。",
        ["msg.mkdir_failed"] = "フォルダ作成に失敗しました:\n{0}",
        ["msg.rename_title"] = "名前の変更",
        ["msg.rename_prompt"] = "新しい名前を入力してください:",
        ["msg.rename_failed"] = "名前変更に失敗しました:\n{0}",
        ["msg.delete_confirm_title"] = "FTPDX - 削除確認",
        ["msg.delete_confirm_dir"] = "サーバー上のフォルダ（中身を含む）を削除しますか？\n\n{0}\n\n※この操作は取り消せません。",
        ["msg.delete_confirm_file"] = "サーバー上のファイルを削除しますか？\n\n{0}\n\n※この操作は取り消せません。",
        ["msg.delete_failed"] = "削除に失敗しました:\n{0}",
        ["bm.save_err_title"] = "FTPDX - 保存エラー",
        ["bm.save_failed"] = "ブックマークの保存に失敗しました:\n{0}",
        ["bm.decrypt_failed_warn"] = "ブックマーク「{0}」に保存されていた認証情報を現在の鍵で復号できませんでした。\nOS キーリングのロック状態や鍵設定を確認してください。\n※既存の暗号化データは消去せず保護しています。再接続する場合はパスワードを再入力してください。",
        ["bm.keyfile_location_notice"] = "認証情報の暗号化マスター鍵は OS キーリングではなくローカル鍵ファイル (0600 権限) に保存されています:\n{0}\n\n※Linux デスクトップで OS キーリング (Secret Service) を使用する場合は `libsecret-tools` (`secret-tool`) を導入してください。",
        ["bm.keyfile_location_log"] = "認証情報マスター鍵はローカル鍵ファイルを使用中です: {0}",
        ["ini.cancel_import_confirm"] = "マスターパスワード入力がキャンセルされました（未復号パスワード: {0:N0} 件）。\n\n未復号のままブックマークの取り込みを続行しますか？\n（「キャンセル」を選ぶと取り込み自体を中止し、既存のブックマークを変更しません）",
        ["bm.del_confirm_title"] = "FTPDX - 削除確認",
        ["bm.del_confirm"] = "ブックマーク「{0}」を削除しますか？",
        ["bm.del_err_title"] = "FTPDX - 削除エラー",
        ["bm.del_failed"] = "ブックマークの削除保存に失敗しました:\n{0}",
        ["ini.busy"] = "転送中は設定インポートを実行できません。完了または中断後に実行してください。",
        ["ini.open_title"] = "インポートする FFFTP / FTPDX 設定ファイル (INI) を選択",
        ["ini.file_filter"] = "INI 設定ファイル (*.ini)|*.ini|すべてのファイル (*.*)|*.*",
        ["ini.err_title"] = "FTPDX - インポートエラー",
        ["ini.parse_failed"] = "INI ファイルの解析に失敗しました:\n{0}",
        ["ini.no_hosts_title"] = "FTPDX - インポート",
        ["ini.no_hosts"] = "インポート可能なホスト設定が見つかりませんでした。\nFFFTP の「接続 → 設定 → 設定をファイルに保存」で作成した INI ファイルを選択してください。",
        ["ini.no_hosts_encrypted_all"] = "この INI ファイルは FFFTP の「マスターパスワードで全設定を暗号化する」形式 (EncryptedOptions / EncryptAll=1) で保存されているため、現在の FTPDX では取り込めません。\n\n既存のブックマークを保護するため取り込みを中止しました。\nFFFTP 側で「マスターパスワードで全設定を暗号化する」を一時的にオフにして INI を再保存してから取り込んでください。",
        ["ini.encrypted_all_abort"] = "全設定暗号化 INI (EncryptedOptions) のマスターパスワードが一致しなかったため、ホスト設定を 1 件も復号できませんでした。\n既存のブックマークは変更せずに取り込みを中止しました。",
        ["ini.master_title"] = "FFFTP マスターパスワードの入力",
        ["ini.master_prompt_first"] = "{0} 件のパスワードが標準鍵で復号できませんでした。\nFFFTP でカスタムのマスターパスワードを設定している場合は入力してください（スキップでパスワード未設定のまま続行）。",
        ["ini.master_prompt_retry"] = "入力されたマスターパスワードでは {0} 件のパスワードを復号できませんでした。\n正しいマスターパスワードを再入力してください（スキップで続行）。",
        ["ini.import_done_title"] = "FTPDX - INI インポート完了",
        ["ini.import_done_header"] = "INI ファイルからの設定移行が完了しました（パスワードは Windows DPAPI で再暗号化保存済み）。",
        ["ini.import_done_enc"] = "・文字コード: {0}",
        ["ini.import_done_replace"] = "・取り込み件数 (全置換): {0:N0} 件",
        ["ini.import_done_merge"] = "・新規追加: {0:N0} 件 / 同名上書き: {1:N0} 件",
        ["ini.import_done_groups"] = "・グループ見出し除外: {0:N0} 件",
        ["ini.import_done_decrypted"] = "・暗号化パスワード復号成功: {0:N0} 件",
        ["ini.import_done_undecrypted"] = "[注意] {0:N0} 件はパスワードを復号できませんでした（接続前に再入力してください）:",
        ["ini.import_done_more"] = "  ...ほか {0:N0} 件",
        ["ini.undecrypted_confirm_save"] = "{0} 件のホストのパスワードを復号できませんでした:\n{1}\n\nこのまま取り込みを続行しますか？\n・接続先（ホスト／ポート／ユーザー／暗号化）が一致する同名ブックマークは既存レコードごと保護されます。\n・接続先が異なる同名行は既存レコードを保護したまま認証情報空欄の別ブックマークとして登録されます。\n\n「いいえ」を選ぶとブックマークを変更せずに中止します。",
        ["ini.import_failed"] = "インポート中にエラーが発生しました:\n{0}",
        ["ini.export_empty_title"] = "FTPDX - INI エクスポート",
        ["ini.export_empty"] = "エクスポートするブックマークが登録されていません。\n先に接続設定を「保存」してから実行してください。",
        ["ini.save_title"] = "FFFTP 互換 INI ファイルとして保存",
        ["ini.export_done_title"] = "FTPDX - INI エクスポート完了",
        ["ini.export_no_ftp_only"] = "FFFTP 互換 INI 形式で出力できる FTP / FTPS ブックマークがありません（{0} 件の SFTP / WebDAV / Amazon S3 ブックマークは INI 非対応です）。\n全プロトコルの移行には %APPDATA%\\FTPDX\\bookmarks.json をご利用ください。",
        ["ini.export_skipped_non_ftp"] = "※ SFTP / WebDAV / Amazon S3 のブックマーク {0} 件は FFFTP 互換 INI 非対応のため除外しました:\n  {1}\n（全プロトコルの設定移行には %APPDATA%\\FTPDX\\bookmarks.json をご利用ください）",
        ["ini.export_done_body"] = "ブックマーク {0:N0} 件を FFFTP 互換 INI ファイルへ保存しました。\n\n保存先:\n{1}\n\n{2}",
        ["ini.export_note_enc"] = "※パスワードは AES-256-CBC (0C形式) で暗号化して出力しています。",
        ["ini.export_note_no_pass"] = "※パスワードは除外して出力しました。",
        ["ini.export_err_title"] = "FTPDX - エクスポートエラー",
        ["ini.export_failed"] = "エクスポート中にエラーが発生しました:\n{0}",
        ["ini.dlg_import_title"] = "INI ファイルからインポート (FFFTP / FTPDX)",
        ["ini.dlg_import_summary"] = "ファイル: {0}\n検出ホスト: {1:N0} 件 / グループ見出し: {2:N0} 件 / 暗号化PW: {3:N0} 件\n文字コード: {4}",
        ["ini.dlg_import_merge"] = "既存ブックマークへ追加・同名上書き（推奨）",
        ["ini.dlg_import_replace"] = "既存ブックマークをすべて置き換える",
        ["ini.dlg_import_group"] = "FFFTP のグループ名をブックマーク名に含める（例: グループ / ホスト名）",
        ["ini.dlg_import_master"] = "マスターパスワード（未設定・標準のままの場合は空欄でOK）:",
        ["ini.dlg_import_ok"] = "インポート実行",
        ["ini.dlg_export_title"] = "INI ファイルへエクスポート (FFFTP 互換)",
        ["ini.dlg_export_info"] = "現在のブックマーク {0:N0} 件を FFFTP 互換 INI 形式で保存します。\nFTPDX の抽出フォルダ設定や並列数も拡張キーとして併記されます。",
        ["ini.dlg_export_pass"] = "パスワードを暗号化 (AES-256-CBC / 0C形式) して含める",
        ["ini.dlg_export_master"] = "暗号化マスターパスワード（パスワード出力時は任意の鍵を設定してください）:",
        ["msg.retry_site_mismatch"] = "失敗ジョブの元の接続先 ({0}) と現在の接続先 ({1}) が異なるため、別サーバーへの誤転送を防ぐ目的で再試行をブロックしました。\n元のサーバーへ再接続してから再試行してください。",
        ["preview.scan_errors"] = "\n⚠ 探索エラー / 除外項目: {0:N0} 件（詳細はログをご確認ください）",
        ["ini.dlg_export_weak_compat"] = "FFFTP 既定固定鍵互換モードを使用する（非推奨・鍵が公開値のため機密環境では非推奨）",
        ["ini.dlg_export_master_required"] = "パスワードを含めて INI 出力する場合は、任意のマスターパスワードを入力してください。\n（FFFTP 既定固定鍵で出力する必要がある場合のみ互換モードにチェックを入れてください）",
        ["ini.dlg_export_default_key_typed"] = "\"DefaultPassword\" は FFFTP の公開既定固定鍵であり、第三者にも知られている鍵です。\nこのまま出力する場合は別の独自マスターパスワードを入力するか、下の「FFFTP既定鍵互換モード」に明示的にチェックを入れてください。",
        ["ini.dlg_export_master_edge_space"] = "FFFTP の標準入力画面はマスターパスワード前後の半角空白を除去するため、先頭または末尾に半角空白を含むマスターパスワードは指定できません。\n前後の半角空白を取り除いてから再度お試しください。",
        ["ini.dlg_export_master_too_long"] = "FFFTP の標準入力画面で復元できるマスターパスワードの上限は UTF-8 で 128 バイトまでです（現在 {0} バイト）。\n128 バイト以内に収まるマスターパスワードを指定してください。",
        ["ini.dlg_export_ok"] = "保存先を選択...",
        ["lang.add_title"] = "追加する言語ファイル (JSON) を選択",
        ["lang.file_filter"] = "言語ファイル (*.json)|*.json|すべてのファイル (*.*)|*.*",
        ["lang.added_title"] = "FTPDX - 言語追加完了",
        ["lang.added_body"] = "言語ファイルを追加し、表示言語を切り替えました。\n\n・言語名: {0} ({1})\n・翻訳キー数: {2:N0} / {3:N0}\n・保存先: {4}",
        ["lang.add_failed_title"] = "FTPDX - 言語追加エラー",
        ["lang.add_failed"] = "言語ファイルの読み込みに失敗しました:\n{0}",
        ["lang.export_title"] = "言語テンプレート (JSON) の保存先を選択",
        ["lang.exported_title"] = "FTPDX - テンプレート出力完了",
        ["lang.exported_body"] = "言語テンプレートを出力しました。\n\n保存先:\n{0}\n\n\"code\" と \"name\" および \"strings\" 内の値を翻訳し、上部メニューの「言語ファイルを追加 (JSON)...」から取り込むだけで新しい言語を追加できます。",
        ["lang.export_failed"] = "言語テンプレートの出力に失敗しました:\n{0}",
        ["lang.reloaded_log"] = "言語リストを再読込しました（利用可能: {0} 言語）",
        ["help.title"] = "FTPDX 操作ガイド",
        ["help.body"] = "【基本操作（FFFTPライク＆誤操作・消失防止）】\n・左ペインが「ローカル(PC)」、右ペインが「ホスト(リモート)」です。\n・フォルダのダブルクリックで中へ移動、一番上の「..」ダブルクリックで親フォルダへ戻ります。\n・左（ローカル）にチェックを入れると「アップロード」ボタンのみ有効、右（リモート）にチェックを入れると「ダウンロード」ボタンのみ有効になります。\n・「プレビュー」ボタンで、最上位階層ベースでどのフォルダ・ファイルが転送されるか事前確認できます。\n・アップロード実行時は開始確認に加えて、リモートに同名ファイルが存在すると上書き確認ダイアログが表示されます（FFFTP互換）。\n・「今後確認なしで上書きする」にチェックすると以降の確認を省略でき、メニュー「コマンド → アップロード時に上書き確認する」からいつでも再有効化できます。\n・ダウンロードは確認なしで即時開始し、Windows大文字小文字重複時は自動連番で消失を防止します。\n・エクスプローラーから左ペインへフォルダをドラッグ＆ドロップすると保存先／送信元を指定でき、右ペインへドロップすると確認後に並列アップロードできます。\n\n【アップロード前自動バックアップ（上書き事故防止）】\n・「アップロード前バックアップ」をONにしてローカル保存先を指定すると、アップロード直前にサーバー側の既存ファイルだけを並列ダウンロードで自動退避します。\n・保存先配下に「サイト名\\日時\\リモート構造」で世代管理され、退避失敗・容量不足時は上書きせずに安全中断します。\n\n【特定フォルダ一括抽出（FTPDXの強み）】\n・「特定フォルダのみ抽出」をONにしてフォルダ名を入力すると、チェックしたリモートフォルダ配下から該当フォルダだけを一括ダウンロードします。\n・/（半角スラッシュ）などファイル名に使えない文字で区切って複数指定できます（例: data/images/logs）。\n\n【テーマ・多言語切替】\n・上部メニュー右側の 太陽／月 アイコンでライトモード・ダークモードをワンクリック切替できます。\n・地球アイコンの言語メニューから日本語・英語の切替や、新しい言語ファイル(JSON)の追加が可能です。\n・メニュー「表示 → Windows 起動時に自動起動する」から自動起動の ON/OFF もいつでも切り替えられます。\n\n【FFFTP からの設定移行 (INI インポート / エクスポート)】\n・FFFTP の「接続 → 設定 → 設定をファイルに保存(INI)」で出力したファイルを「INI読込」で取り込めます。\n・「INI出力」で現在のブックマークを FFFTP 互換の INI ファイルとして別PCへ移行できます。\n\n【ブックマーク前方一致検索】\n・ブックマーク左の検索欄に先頭文字を入力するとプルダウン候補を前方一致で即座に絞り込めます。\n\n【ショートカット】\n・Ctrl+B : ブックマーク検索 / F5 : 一覧更新 / BackSpace : 親フォルダ / Delete : リモート削除 / Esc : 絞り込みクリア",
        ["menu.cmd.preview"] = "転送プレビュー",
        ["action.preview"] = "プレビュー",
        ["tip.preview"] = "チェックしたフォルダ・ファイルがどのようにアップロード／ダウンロードされるか、最上位階層ベースで事前確認します。",
        ["tip.upload_btn"] = "左側（ローカル）にチェックを入れると有効になります。実行前に確認ダイアログが表示されます。",
        ["tip.download_btn"] = "右側（リモート）にチェックを入れると有効になります。確認なしで即座にダウンロードを開始します。",
        ["msg.download_select_first"] = "右側（リモート）でダウンロードしたいファイルまたはフォルダにチェックを入れてください。",
        ["msg.preview_select_first"] = "プレビューする項目を左側（ローカル）または右側（リモート）でチェックしてください。",
        ["msg.upload_confirm_title"] = "FTPDX - アップロード確認",
        ["msg.upload_confirm_body"] = "選択したフォルダやファイルを本当にアップロードしますか？\n\n送信先リモート: {0}\n{3}\n対象項目 ({1:N0} 件):\n{2}",
        ["msg.upload_confirm_more"] = "  ...ほか {0:N0} 件",
        ["msg.upload_confirm_same_dest_warn"] = "\n\n【注意】同じアップロード先へ競合する項目が {0} 件あります（先頭項目のみ送信され、競合した別フォルダの項目・配下は送信されず結果一覧へ未送信エラーとして記録されます）:\n{1}",
        ["msg.upload_conflict_adopted_tag"] = "[採用・送信]",
        ["msg.upload_conflict_skipped_tag"] = "[競合・未送信]",
        ["msg.upload_type_unknown_tag"] = "[種別未確認]",
        ["msg.confirm_unknown_targets_title"] = "種別未確認だった送信対象の最終確認",
        ["msg.confirm_unknown_targets_body"] = "選択時点で種類を確認できなかった {0} 件の対象が、送信開始時点で以下の実体として検出されました。\n意図しないフォルダ全体送信を防ぐため、送信範囲を確認のうえ続行しますか？\n\n{1}",
        ["msg.unknown_target_dir_item"] = "[フォルダ] {0}（配下 {1:N0} ファイル / 合計 {2}）",
        ["msg.unknown_target_file_item"] = "[ファイル] {0}（{1}）",
        ["msg.unknown_target_scan_err_suffix"] = "[探索エラー {0:N0} 件]",
        ["msg.confirm_unknown_targets_summary"] = "対象合計: {0:N0} 件 / 確定送信ファイル: {1:N0} 件 / 合計サイズ: {2}",
        ["msg.confirm_unknown_targets_scan_err_warn"] = "※ 探索エラーが {0:N0} 件発生しています（アクセス拒否等で未探索の項目があるため、表示件数は確定済みの範囲のみです）。",
        ["preview.title_upload"] = "FTPDX - アップロード プレビュー",
        ["preview.title_download"] = "FTPDX - ダウンロード プレビュー",
        ["preview.summary_upload"] = "方向: アップロード (ローカル → リモート)\n送信先リモート: {0}\n上位対象: {1:N0} 件 / 総ファイル数: {2:N0} 件 / 合計サイズ: {3}",
        ["preview.summary_download"] = "方向: ダウンロード (リモート → ローカル)\n保存先ローカル: {0}{1}\n上位対象: {2:N0} 件 / 総ファイル数: {3:N0} 件 (転送予定: {4:N0} / 同サイズスキップ: {5:N0}) / 合計サイズ: {6}",
        ["preview.filter_line"] = "\n抽出フォルダ指定: [{0}]",
        ["preview.tab_top"] = "上位階層プレビュー ({0:N0})",
        ["preview.tab_files"] = "ファイル一覧 ({0:N0})",
        ["preview.col_top_name"] = "名前（最上位階層）",
        ["preview.col_type"] = "種類",
        ["preview.col_files"] = "ファイル数",
        ["preview.col_skip"] = "スキップ",
        ["preview.col_size"] = "合計サイズ",
        ["preview.col_dest"] = "転送先パス",
        ["preview.col_action"] = "動作",
        ["preview.col_src"] = "転送元パス",
        ["preview.act_upload"] = "アップロード",
        ["preview.act_download"] = "ダウンロード",
        ["preview.act_skip"] = "スキップ",
        ["preview.truncated_note"] = "※先頭 {0:N0} 件を表示中（全 {1:N0} 件）",
        ["preview.btn_run_upload"] = "このままアップロード...",
        ["preview.btn_run_download"] = "このままダウンロード",
        ["preview.btn_close"] = "閉じる",
        ["preview.canceled"] = "プレビューのスキャンを中断しました。",
        ["preview.err"] = "プレビュー取得エラー: {0}",
        ["status.preview_scanning"] = "プレビュー用にスキャン中... 検出済み: {0:N0} ファイル | 位置: {1}",
        ["menu.cmd.confirm_overwrite"] = "アップロード時に上書き確認する",
        ["menu.cmd.upload_backup"] = "アップロード前にサーバー既存ファイルを自動バックアップ",
        ["menu.cmd.select_backup_dir"] = "アップロード前バックアップ先フォルダを設定...",
        ["menu.cmd.open_backup_dir"] = "バックアップ先フォルダを開く",
        ["menu.cmd.remote_archive_settings"] = "サーバー側旧ファイル自動保存設定(&S)...",
        ["menu.cmd.remote_archive_open_trash"] = "サーバーのごみ箱フォルダを開く(&T)",
        ["action.remote_archive_label"] = "サーバー旧版:",
        ["action.remote_archive_trash_ph"] = "/.ftpdx_trash",
        ["action.remote_archive_settings"] = "詳細...",
        ["action.remote_archive_open_trash"] = "ごみ箱",
        ["remote_archive.mode_off"] = "残さない (OFF)",
        ["remote_archive.mode_rename"] = "同フォルダに改名 (.bak)",
        ["remote_archive.mode_trash"] = "サーバーごみ箱へ移動",
        ["remote_archive.confirm_off"] = "サーバー側旧ファイル保存: OFF（通常の上書き）",
        ["remote_archive.confirm_rename"] = "サーバー側旧ファイル保存: ON（同フォルダに .日時.bak へ改名して保持）",
        ["remote_archive.confirm_trash"] = "サーバー側旧ファイル保存: ON（{0}/日時/... へ移動して保持）",
        ["remote_archive.trash_invalid"] = "サーバー上の退避フォルダ（ごみ箱）の設定が不正です:\n{0}",
        ["remote_archive.cyclic_blocked"] = "アップロード先 ({0}) がサーバー退避フォルダ ({1}) 配下にあるため、循環退避を防ぐ目的でアップロードを中止しました。",
        ["remote_archive.dlg_title"] = "サーバー側 旧ファイル自動保存設定",
        ["remote_archive.dlg_desc"] = "アップロードで既存ファイルを上書きする前に、サーバー上の旧ファイルを自動で改名またはごみ箱フォルダへ移動して残します（FTP / FTPS 両対応・PC側バックアップとも併用可能）。",
        ["remote_archive.radio_off"] = "残さない（OFF：通常のアトミック安全上書きのみ）",
        ["remote_archive.radio_rename"] = "同じフォルダ内で改名して残す（例: file.php → file.php.20261208_195730.bak）",
        ["remote_archive.radio_trash"] = "サーバー上の退避フォルダ（ごみ箱）へ元の階層ごと移動する",
        ["remote_archive.trash_dir_label"] = "退避フォルダ:",
        ["remote_archive.reset_default"] = "初期値に戻す",
        ["remote_archive.preview_off"] = "保存先プレビュー: 旧ファイルはサーバー上に残りません（切替中の一時退避のみ実行）。",
        ["remote_archive.preview_example"] = "保存先プレビュー:\n  元ファイル: {0}\n  旧ファイル保存先: {1}",
        ["remote_archive.preview_error"] = "設定エラー: {0}",
        ["remote_archive.security_tip"] = "【セキュリティ注意】.bak 拡張子はアクセス制御ではありません。Web公開フォルダ内で改名すると PHP 等のソースコード（DBパスワード・APIキー等）が生のままダウンロードされたり実行されたりする危険があります。また FTP の / は Web 公開ルートと同一の場合があるため、ごみ箱先も Web 公開ルート外かアクセス制限済みであることを必ず確認してください。",
        ["remote_archive.trash_not_created_yet"] = "サーバー上に退避フォルダ ({0}) はまだ作成されていません。\n「サーバーごみ箱へ移動」が有効な状態で既存ファイルを上書きアップロードすると自動で作成されます。",
        ["remote_archive.trash_open_err"] = "サーバー上の退避フォルダ ({0}) を開けませんでした:\n{1}",
        ["remote_archive.s3_bucket_required_for_trash"] = "Amazon S3 でバケット未指定（全バケット一覧モード）のまま「サーバーごみ箱へ移動」を使う場合は、バケット名を含めたパス（例: /my-bucket/.ftpdx_trash）を指定するか、接続設定でバケット名を指定してください。\n現在の指定: {0}",
        ["remote_archive.confirm_rename_warn"] = "  ※ 注意: Web公開フォルダ内の .bak はソースコード露出・実行の危険があります（公開領域ではPC側バックアップまたは公開ルート外のごみ箱を推奨）。",
        ["remote_archive.confirm_trash_warn"] = "  ※ 注意: 退避フォルダが HTTP 公開ルート外、またはアクセス制限済みであることをご確認ください。",
        ["remote_archive.risk_confirm_title"] = "サーバー側旧ファイル保存のセキュリティ確認",
        ["remote_archive.risk_target_unset"] = "（未接続・接続先未指定）",
        ["remote_archive.risk_confirm_rename"] = "【セキュリティ警告】\n対象接続先: {0}\n\n「同フォルダに改名 (.bak)」を有効にすると、上書き前の旧ファイル（例: config.php.20261208_210600.bak）が同じフォルダに残ります。\n\nWeb公開フォルダ（httpdocs / public_html 等）では、サーバー設定によって .bak ファイルが PHP として処理されず生のソースコード（DB接続情報・APIキー・認証情報など）が外部へ配信されたり、複数拡張子設定により実行されたりする危険があります。\n\nこの接続先での公開領域への影響を確認のうえ、このモードを有効にしますか？",
        ["remote_archive.risk_confirm_trash"] = "【セキュリティ警告】\n対象接続先: {0}\n退避フォルダ: {1}\n\nFTP 上のルート「/」は、Web サーバーの公開ルート（httpdocs / public_html 等）と同一の場合があります。FTPDX からは HTTP 公開範囲やアクセス制限を自動判定できません。\n\nこの接続先において、指定した退避フォルダが Web 公開ルート外にある、または .htaccess 等で外部アクセスが確実に遮断されていることを確認済みですか？",
        ["menu.cmd.pending_recovery"] = "復旧保留の確認・解決...",
        ["recovery.title"] = "復旧保留の確認・解決 (安全アップロード保護)",
        ["recovery.desc"] = "通信断や曖昧な応答により保護ロック中のリモートファイル一覧です。「サーバー状態を確認」で最新サイズ・日時を比較し、適切な解決方法を選択してください。",
        ["recovery.none"] = "現在接続中のサーバーに未解決の復旧保留はありません。",
        ["recovery.load_err"] = "復旧ジャーナルの読み込みに失敗しました:\n{0}",
        ["recovery.connect_prompt"] = "接続先サーバー ({1}) に未解決または手動確認待ちの復旧保留が {0:N0} 件あります。\n今すぐ「復旧保留の確認・解決」画面を開きますか？",
        ["recovery.col_path"] = "対象リモートパス",
        ["recovery.col_state"] = "保護状態",
        ["recovery.col_old"] = "退避ファイル (.ftpdxold)",
        ["recovery.col_updated"] = "更新日時 (UTC)",
        ["recovery.col_note"] = "詳細メモ",
        ["recovery.btn_inspect"] = "サーバー状態を確認",
        ["recovery.btn_restore_old"] = "旧ファイル(.ftpdxold)へ復元",
        ["recovery.btn_keep_main"] = "現在の本ファイルを採用(退避削除)",
        ["recovery.btn_keep_both"] = "両方保持してロック解除",
        ["recovery.confirm_restore_old"] = "退避ファイル ({0}) を本ファイル ({1}) へ復元しますか？\n現在の本ファイルがある場合は上書き置換されます。",
        ["recovery.confirm_keep_main"] = "現在の本ファイル ({0}) を採用し、旧退避ファイル ({1}) を削除してロック解除しますか？",
        ["recovery.confirm_keep_both"] = "本ファイルと退避ファイルの両方をサーバー上に保持したまま、({0}) の保護ロックを解除しますか？",
        ["recovery.inspect_hint"] = "※ 誤操作防止のため、まず「サーバー状態を確認」を押して最新状態を確認してください。",
        ["recovery.btn_restore_temp"] = "一時ファイル(.ftpdxtmp)から復元",
        ["recovery.confirm_restore_temp"] = "サイズ整合が確認された一時ファイル ({0}) を本ファイル ({1}) として復元しますか？",
        ["recovery.btn_download_cand"] = "候補をローカル保存...",
        ["recovery.btn_restore_cur"] = "退避カレント(.ftpdxcur)から復元",
        ["recovery.confirm_restore_cur"] = "退避済みカレントファイル ({0}) を本ファイル ({1}) へ復元しますか？",
        ["recovery.download_dir_desc"] = "復旧候補ファイル（内容確認用）の保存先フォルダを選択してください",
        ["recovery.download_done"] = "確認用の復旧候補ファイル {0:N0} 件をローカルへ保存しました:\n{1}",
        ["recovery.cand_header"] = "サーバー上の復旧候補ファイル一覧（選択して個別復元・削除できます）:",
        ["recovery.cand_col_kind"] = "種別",
        ["recovery.cand_col_path"] = "リモートパス",
        ["recovery.cand_col_status"] = "存在状態",
        ["recovery.cand_col_size"] = "サイズ",
        ["recovery.cand_col_mod"] = "更新日時 (UTC)",
        ["recovery.btn_restore_selected"] = "選択候補を本ファイルへ復元",
        ["recovery.btn_delete_selected"] = "選択補助候補のみ削除",
        ["recovery.btn_keep_all_unlock"] = "全ファイルを保持してロック解除",
        ["recovery.confirm_restore_selected"] = "選択された候補 [{0}] ({1}) を本ファイル ({2}) へ安全復元しますか？\n※現在の本ファイルが存在する場合は退避ファイル(.ftpdxcur)として安全保持され、他の候補ファイルも自動削除されません。",
        ["recovery.confirm_delete_selected"] = "選択された補助候補ファイル [{0}] ({1}) のみをサーバーから削除しますか？\n※本ファイルや他の候補ファイルは削除されません。",
        ["recovery.confirm_keep_main_list"] = "現在の本ファイル ({0}) を採用し、以下の承認済み補助ファイルのみをサーバーから削除してロック解除しますか？\n\n{1}",
        ["recovery.confirm_keep_all_unlock"] = "サーバー上のすべての既存ファイル（本ファイル・退避ファイル・過去履歴・一時ファイル）を一切削除せずそのまま保持して、({0}) の保護ロックのみ解除しますか？",
        ["recovery.btn_close_all_gone"] = "復旧対象なし・ロック解除",
        ["recovery.confirm_close_all_gone"] = "サーバー上に本ファイルおよびすべての復旧候補ファイルが存在しないことを確認済みです。\n({0}) の復旧を終了してロックを解除し、再転送を許可しますか？",
        ["recovery.busy_close_blocked"] = "復旧処理を実行中です。安全のため完了するまで画面を閉じられません。",
        ["msg.session_changed_abort"] = "接続先またはセッションが変更されたため、誤操作防止のため処理を中止しました。",
        ["msg.remote_dir_unavailable"] = "現在のリモートフォルダ一覧が未取得または無効なため転送を実行できません。再読み込み後に再試行してください。",
        ["action.backup_check"] = "アップロード前バックアップ",
        ["action.backup_ph"] = "バックアップ保存先フォルダを指定...",
        ["action.backup_browse"] = "参照...",
        ["action.backup_open"] = "開く",
        ["tip.backup_check"] = "ONにすると、アップロード直前にサーバー上の既存ファイルだけを並列ダウンロードで自動退避します（退避失敗時は上書きを安全中断）。",
        ["tip.backup_dir"] = "サーバー既存ファイルのバックアップ保存先ルートフォルダ（配下に「サイト名\\日時\\リモート構造」で自動保存されます）。",
        ["tip.backup_browse"] = "アップロード前バックアップの保存先フォルダを選択します。",
        ["tip.backup_open"] = "指定中のバックアップ先フォルダをエクスプローラーで開きます。",
        ["backup.browse_desc"] = "アップロード前自動バックアップの保存先フォルダを選択してください",
        ["backup.dir_required"] = "「アップロード前バックアップ」がONですが、バックアップ先フォルダが未設定です。\n保存先フォルダを選択してください。",
        ["backup.dir_invalid"] = "バックアップ先フォルダが無効または作成できません:\n{0}",
        ["backup.low_space"] = "バックアップ先ドライブの空き容量が不足しています（空き: {0}）。\n安全のためアップロードを中止しました。",
        ["backup.confirm_on"] = "事前自動バックアップ: ON\n  保存先: {0}",
        ["backup.confirm_off"] = "事前自動バックアップ: OFF",
        ["backup.preview_on"] = "\n事前自動バックアップ: ON ({0})",
        ["backup.preview_off"] = "\n事前自動バックアップ: OFF",
        ["backup.confirm_unset"] = "事前自動バックアップ: ON（保存先未指定・実行前に選択します）",
        ["backup.preview_unset"] = "\n事前自動バックアップ: ON（保存先未指定・実行前に選択）",
        ["backup.aborted_title"] = "アップロード安全中断（バックアップ失敗）",
        ["backup.aborted_body"] = "アップロード前のサーバーファイル退避に失敗したため、既存ファイルを保護してアップロードを中止しました。\n\n理由:\n{0}",
        ["backup.aborted_status"] = "安全中断: バックアップ失敗のためアップロードを中止しました",
        ["backup.done_suffix"] = " / 事前退避: {0:N0}件",
        ["backup.reconcile_canceled_suffix"] = " / バックアップ最終検証は中断 (確認済み {0:N0} 件)",
        ["backup.reconcile_unconfirmed_suffix"] = " / バックアップ最終検証は保留 ({1}: 確認済み {0:N0} 件)",
        ["action.diff_toggle"] = "差分比較",
        ["action.diff_filter_all"] = "差分: すべて",
        ["action.diff_filter_diff"] = "差分のみ",
        ["action.diff_filter_local"] = "ローカルのみ",
        ["action.diff_filter_remote"] = "リモートのみ",
        ["action.diff_filter_updated"] = "更新ファイル",
        ["action.diff_filter_incomparable"] = "比較不能",
        ["action.sync_browse"] = "左右連動",
        ["action.show_hidden"] = "隠しファイル表示",
        ["action.site_protection"] = "環境・保護設定...",
        ["pane.local_search_ph"] = "ローカル絞り込み (* ? 対応)...",
        ["pane.search_clear"] = "×",
        ["pane.filtered_count"] = "表示 {0:N0} / 全 {1:N0} 件",
        ["pane.hidden_checked_warn"] = "（非表示の選択済み: {0:N0} 件）",
        ["pane.hidden_remote_incomplete"] = "※ サーバー仕様により隠しファイルが一覧に一部含まれない場合があります",
        ["diff.legend_title"] = "差分凡例:",
        ["diff.status.local_only"] = "ローカルのみ",
        ["diff.status.remote_only"] = "リモートのみ",
        ["diff.status.size_diff"] = "サイズ相違",
        ["diff.status.time_diff"] = "更新日時相違",
        ["diff.status.type_mismatch"] = "種類相違(ファイル/フォルダ)",
        ["diff.status.match"] = "サイズ・日時一致（※内容同一は未保証）",
        ["diff.status.incomparable"] = "比較不能",
        ["diff.status.uncompared"] = "未比較",
        ["diff.paused_sync_mismatch"] = "※ 左右連動の対応フォルダが不一致のため差分比較を一時停止しています",
        ["diff.not_connected"] = "※ 接続すると左右の差分比較を表示します",
        ["diff.tooltip_match_note"] = "サイズと更新日時は一致しています（ファイル内容の完全一致は保証されません）",
        ["sync.missing_remote"] = "左右連動: 対応するリモートフォルダが見つかりません（自動作成は行いません）: {0}",
        ["sync.missing_local"] = "左右連動: 対応するローカルフォルダが見つかりません（自動作成は行いません）: {0}",
        ["sync.out_of_root"] = "左右連動: 起点フォルダの範囲外へ移動したため連動を一時停止しました ({0})",
        ["sync.enabled_roots"] = "左右連動 ON (ローカル起点: {0} ↔ リモート起点: {1})",
        ["env.unset"] = "未設定",
        ["env.production"] = "本番環境",
        ["env.staging"] = "テスト環境",
        ["env.development"] = "開発環境",
        ["env.other"] = "その他",
        ["protect.normal"] = "通常モード",
        ["protect.strict_confirm"] = "確認強化モード",
        ["protect.read_only"] = "読み取り専用モード",
        ["ws.unrestricted"] = "制限なし",
        ["ws.warn"] = "範囲外アップロード時に警告",
        ["ws.block"] = "範囲外アップロードを禁止",
        ["site_dlg.title"] = "接続先の環境区分・カラー・保護・作業フォルダ設定",
        ["site_dlg.header"] = "ブックマーク「{0}」の識別・誤アップロード防止設定",
        ["site_dlg.env_label"] = "環境区分:",
        ["site_dlg.color_label"] = "識別カラー (#RRGGBB):",
        ["site_dlg.color_reset"] = "環境推奨色へ戻す",
        ["site_dlg.protect_label"] = "サーバー保護レベル:",
        ["site_dlg.require_backup"] = "重要サーバー保護: 上書き時に PC 側自動バックアップを必須にする",
        ["site_dlg.sync_default"] = "接続時に左右ペイン連動移動を既定で有効にする",
        ["site_dlg.local_ws_mode"] = "ローカル作業フォルダ制限:",
        ["site_dlg.local_ws_root_hint"] = "主作業フォルダ（現在のブックマーク初期ローカルフォルダ）: {0}",
        ["site_dlg.local_ws_extra"] = "追加の許可ローカル作業フォルダ（1行に1パス）:",
        ["site_dlg.remote_ws_mode"] = "リモート起点フォルダ制限:",
        ["site_dlg.remote_ws_root_hint"] = "リモート起点フォルダ（現在のブックマーク初期リモートフォルダ）: {0}",
        ["site_dlg.invalid_color"] = "識別カラーは #RRGGBB 形式（例: #DC2626）または空欄で指定してください。",
        ["site_dlg.save_btn"] = "設定を反映",
        ["protect.readonly_blocked"] = "読み取り専用モードの接続先 ({0}) では「{1}」を実行できません。\nブックマークの「環境・保護設定...」から保護レベルを変更してください。",
        ["protect.strict_upload_title"] = "{0}へのアップロード確認",
        ["protect.strict_upload_btn"] = "{0}へアップロード",
        ["protect.strict_upload_body"] = "【{0}へのアップロード】\n\nブックマーク: {1}\n環境区分: {0}\n接続先: {2} ({3}:{4})\nユーザー: {5}\n保護レベル: {6}\n\nローカル送信元（選択上位 {7:N0} 件）:\n{8}\n\nリモート転送先: {9}\n件数・容量注記: {10}\nバックアップ設定:\n{11}",
        ["protect.strict_count_unscanned"] = "※ フォルダ配下の総件数・上書き件数・合計容量は探索前につき未確定です（事前確認は「プレビュー」を使用してください）。",
        ["protect.strict_count_previewed"] = "転送予定: {0:N0} ファイル / 合計容量: {1}（上書き確認は転送時に個別または設定に従い適用）",
        ["protect.backup_off_warn"] = "⚠ 注意: この重要サーバーで PC 側自動バックアップが無効になっています。",
        ["msg.upload_confirm_backup_on"] = "PC 側自動バックアップ: ON（保存先: {0}）",
        ["protect.backup_required_block"] = "この接続先 ({0}) は上書き時の PC 側自動バックアップが必須に設定されています。\nPC 側自動バックアップを ON にし、保存先フォルダを指定してから再実行してください。",
        ["protect.ws_blocked_title"] = "作業フォルダ外からのアップロードを禁止しました",
        ["protect.ws_blocked_body"] = "接続先「{0}」({1}) の保護設定により、許可された作業フォルダ範囲外からのアップロードを中止しました。\n\n詳細: {2}\n対象例:\n{3}",
        ["protect.ws_warn_title"] = "作業フォルダ外からのアップロード警告",
        ["protect.ws_warn_body"] = "接続先「{0}」({1}) に設定された作業フォルダの範囲外からアップロードしようとしています。\n別のサイト向けファイルを誤って送信しようとしていないか確認してください。\n\n詳細: {2}\n対象例:\n{3}\n\nこのままアップロードを続行しますか？",
        ["protect.strict_mutation_confirm"] = "【{0} 確認強化】\n接続先: {1} ({2})\n操作: {3}\n対象: {4}\n\nこの操作を実行してもよろしいですか？",
        ["preview.hidden_notice"] = "\n※ この転送予定には隠しファイル（.htaccess / .env 等）が {0:N0} 件含まれています（一覧で非表示でもフォルダ一括転送の対象になります）。",
        ["menu.conn.site_protection"] = "接続先の環境・保護・作業フォルダ設定...",
        ["menu.view.diff_toggle"] = "ファイルの差分比較を表示",
        ["menu.view.sync_browse"] = "左右ペインの連動移動",
        ["menu.view.show_hidden"] = "隠しファイル・フォルダを表示",
        ["backup.reconcile_integrity_failed_suffix"] = " / ⚠ バックアップ異常検出 (異常 {1:N0} 件 / 健全 {0:N0} 件)",
        ["recovery.connect_readonly_deferred"] = "この接続先 ({1}) は「読み取り専用モード」のため、未解決の復旧ジャーナル {0:N0} 件に対する自動復旧（サーバー変更）を保留しました（ジャーナルは安全に保持されています）。\n\n閲覧・ローカルへの退避ダウンロードのみ可能な確認ダイアログを開きますか？",
        ["recovery.readonly_banner"] = "🔒 読み取り専用モード: サーバーを変更する復旧操作は無効化されています（状態確認・ローカルへのダウンロードのみ可能）。",
        ["site_dlg.workspace_root_required"] = "作業フォルダ制限を「警告」または「禁止」にする場合は、主作業フォルダまたは追加の許可フォルダを1件以上設定してください。",
        ["backup.reconcile_manifest_incomplete_suffix"] = " / ⚠ バックアップ管理情報欠落 (欠落 {1:N0} 件 / 健全 {0:N0} 件)",
        ["site_dlg.remote_ws_root_label"] = "リモート起点フォルダ（保護範囲、未設定=空欄、ルート明示許可=/）:",
        ["site_dlg.remote_ws_root_required"] = "リモート起点フォルダ制限を「警告」または「禁止」にする場合は、リモート起点フォルダ（例: /httpdocs または明示的に /）を指定してください。",
        ["site_dlg.case_mode_label"] = "ファイル名の大文字・小文字比較:",
        ["case_mode.auto"] = "自動判定（推奨）",
        ["case_mode.sensitive"] = "大文字・小文字を区別する",
        ["case_mode.insensitive"] = "大文字・小文字を区別しない",
        ["diff.case_badge_sensitive"] = "比較: 大小区別",
        ["diff.case_badge_insensitive"] = "比較: 大小非区別",
        ["diff.case_badge_estimated_suffix"] = "（推定）",
        ["backup.reconcile_manifest_mismatch_suffix"] = " / ⚠ バックアップ管理情報不一致 (不一致 {1:N0} 件 / 健全 {0:N0} 件)",
        ["ui.bm_manage"] = "管理 ▾",
        ["ui.transfer_settings_show"] = "転送設定 ▾",
        ["ui.transfer_settings_hide"] = "転送設定 ▴",
        ["ui.legend_toggle_show"] = "凡例 ▾",
        ["ui.legend_toggle_hide"] = "凡例 ▴",
        ["ui.log_toggle_show"] = "ログ・失敗リスト ▴",
        ["ui.log_toggle_hide"] = "ログ・失敗リスト ▾",
        ["ui.summary_backup_on"] = "事前バックアップ: 有効",
        ["ui.summary_backup_off"] = "事前バックアップ: 無効",
        ["ui.summary_backup_no_dir"] = "⚠ 事前バックアップ: 保存先未指定",
        ["ui.summary_backup_required_warn"] = "⚠ バックアップ必須（現在無効/未指定）",
        ["ui.summary_workers"] = "並列: {0}",
        ["ui.summary_skip_same_on"] = "同サイズ除外: 有効",
        ["ui.summary_skip_same_off"] = "同サイズ除外: 無効",
        ["ui.summary_filter_on"] = "抽出: {0}",
        ["ui.summary_archive_rename"] = "旧版退避: リネーム",
        ["ui.summary_archive_trash"] = "旧版退避: ごみ箱",
        ["ui.session_backup_required"] = "バックアップ必須",
        ["ui.session_pending_recovery"] = "⚠ 未解決復旧: {0:N0} 件",
        ["ui.session_pending_recovery_error"] = "⚠ 復旧状態の確認不可",
        ["fail.detail_title"] = "失敗詳細",
        ["fail.copy_btn"] = "コピー",
        ["fail.copied_status"] = "失敗詳細をクリップボードへコピーしました。",
        ["action.auto_turbo"] = "⚡ Auto-Turbo (自動最適並列)",
        ["tip.auto_turbo"] = "5 並列から開始し、エラーがなければ段階的に最大並列数（FTP/SFTP: 32、S3/WebDAV: 64）まで自動高速化します。421 や接続制限を検知した瞬間にそのサーバーの安全上限を自動学習して安定稼働へ切り替えます。",
        ["ui.summary_auto_turbo"] = "⚡ Auto-Turbo (最大{0})",
        ["ui.summary_workers_high_warn"] = "⚠ 並列: {0} (高並列注意)",
        ["warn.high_workers_title"] = "高並列設定の注意",
        ["warn.high_workers_ftp"] = "並列数を {0}（11 以上）に設定しようとしています。\n\n多くの FTP / FTPS / SFTP サーバー（共用サーバー・ProFTPD・OpenSSH 等）は同一 IP からの同時接続上限が 5〜10 本に制限されており、高並列接続を行うと 421 エラーや Fail2ban による一時 IP ブロックが発生する可能性があります。\n\n通常のサーバーでは「⚡ Auto-Turbo（自動最適並列）」の利用を推奨します。このまま {0} 並列に設定しますか？",
        ["warn.high_workers_http"] = "並列数を {0}（11 以上）に設定しようとしています。\n\nAmazon S3 / WebDAV は最大 64 並列の高速転送に対応していますが、サーバーや回線によっては 429 レート制限・帯域圧迫が生じる場合があります。\n\nこのまま {0} 並列に設定しますか？",
        ["tip.workers_dynamic"] = "同時転送ワーカー数（FTP/FTPS/SFTP: 最大 32、Amazon S3/WebDAV: 最大 64。11 以上はサーバー負荷・制限に注意）",
        ["status.auto_turbo_active"] = "⚡ Auto-Turbo: {0}並列",
        ["status.auto_turbo_learned"] = "⚡ Auto-Turbo: {0}並列 (上限学習済)",
        ["menu.cmd.reset_auto_turbo_cap"] = "⚡ Auto-Turbo 学習上限をリセット(&T)",
        ["status.auto_turbo_cap_reset"] = "Auto-Turbo のサーバー別学習済み並列上限をリセットしました。",
        ["msg.transfer_security_stopped"] = "{0}をセキュリティ検証拒否のため安全停止しました（未完了: {1:N0} 件）: {2}",
        ["msg.transfer_worker_abort_suffix"] = " / ⚠ 異常終了: {0}",
        ["ui.failed_badge_alert"] = "⚠ 失敗: {0:N0} 件",
        ["ui.unsaved_protection_tip"] = "環境・保護設定に未保存の変更があります。「保存」でブックマークへ保存してください。",
        ["ui.security_flag_cert"] = "⚠ 証明書検証スキップ",
        ["ui.security_flag_http"] = "⚠ 平文HTTP",
        ["ui.security_flag_key"] = "🔑 SSH鍵指定",
        ["menu.view.transfer_settings"] = "転送設定パネルを表示",
        ["menu.view.bottom_log"] = "ログ・失敗リストを表示",
        ["site_dlg.tab_env"] = "A. 環境・識別",
        ["site_dlg.tab_protect"] = "B. サーバー保護",
        ["site_dlg.tab_workspace"] = "C. 作業フォルダ制限",
        ["site_dlg.tab_compare"] = "D. 比較・操作設定",
        ["site_dlg.add_folder_btn"] = "フォルダ参照して追加...",
        ["site_dlg.remove_folder_btn"] = "選択フォルダを削除",
        ["site_dlg.s3_case_locked_note"] = "※ Amazon S3 ではオブジェクトキー仕様により常に大文字・小文字を区別します（変更不可）。",
        ["site_dlg.apply_unsaved_btn"] = "画面へ反映（後で保存）",
        ["site_dlg.apply_and_save_btn"] = "反映してブックマーク保存",
        ["site_dlg.protect_notice"] = "・確認強化モード: アップロード・削除・改名・権限変更の前に環境名入り専用確認を表示します。\n・読み取り専用モード: GUI 操作と Core エンジンの双方でサーバー変更を完全拒否し、自動復旧も保留します。",
        ["site_dlg.add_current_local_btn"] = "現在のローカルフォルダを追加",
        ["site_dlg.set_current_remote_btn"] = "現在のリモートパスをセット",
        ["status.backing_up"] = "事前バックアップ中: {0:N0}/{1:N0} 件確認 (退避済み {2:N0} 件) {3}",
        ["overwrite.title"] = "FTPDX - ファイル上書き確認",
        ["overwrite.header"] = "リモートサーバー上に同名のファイルが既に存在します。上書きしますか？",
        ["overwrite.remote_path"] = "リモートパス: {0}",
        ["overwrite.local_info"] = "送信元 (ローカル): {0}  /  更新日時: {1}",
        ["overwrite.remote_info"] = "既存 (リモート): {0}  /  更新日時: {1}",
        ["overwrite.unknown"] = "不明",
        ["overwrite.always_check"] = "今後確認なしで上書きする",
        ["overwrite.always_hint"] = "※チェックを入れると以降の確認を省略します（メニュー「コマンド → アップロード時に上書き確認する」からいつでも元に戻せます）。",
        ["overwrite.no_metadata_warn"] = "※ このサーバーはサイズ・更新日時・ハッシュの取得に対応していないため、確認画面の表示中や直前に発生した別更新を自動検知できません。内容を十分確認のうえ選択してください。",
        ["overwrite.btn_overwrite"] = "上書き",
        ["overwrite.btn_skip"] = "スキップ",
        ["overwrite.btn_skip_all"] = "すべてスキップ",
        ["overwrite.btn_cancel"] = "転送中止",
        ["msg.name_invalid_dots"] = "「.」や「..」はファイル名・フォルダ名として使用できません。",
        ["msg.rename_exists"] = "同名のファイルまたはフォルダが既に存在するため、上書き消失を防ぐ目的で名前変更を中止しました:\n{0}",
        ["menu.view.run_at_startup"] = "Windows 起動時に自動起動する",
        ["msg.startup_err"] = "Windows 自動起動設定の更新に失敗しました:\n{0}",
    };

    private static readonly Dictionary<string, string> BuiltInEn = new(StringComparer.Ordinal)
    {
        ["app.title"] = "FTPDX {0} — Lightweight Resilient Parallel FTP/FTPS Client",
        ["app.about_title"] = "About FTPDX",
        ["app.about_body"] = "FTPDX {0}\nLightweight, high-speed, resilient parallel FTP/FTPS client for Windows\n\nAuthor: salessystem-inc\nWebsite: https://ftpdx.jp/\nRepository: https://github.com/salessystem-inc/ftpdx\nLicense: MIT License",
        ["app.err_title"] = "FTPDX - Error",
        ["app.err_unhandled"] = "An unexpected error was caught (the application will continue):\n{0}",
        ["app.err_fatal"] = "A fatal error occurred:\n{0}",
        ["menu.conn"] = "&Connection",
        ["menu.conn.connect"] = "Connect to Server",
        ["menu.conn.disconnect"] = "Disconnect",
        ["menu.conn.search_bm"] = "Prefix-Search Bookmarks (Ctrl+B)",
        ["menu.conn.save_bm"] = "Save Current Settings as Bookmark",
        ["menu.conn.del_bm"] = "Delete Selected Bookmark",
        ["menu.conn.migrate"] = "Migrate Settings (FFFTP INI)",
        ["menu.conn.import_ini"] = "Import from INI File (FFFTP / FTPDX)...",
        ["menu.conn.export_ini"] = "Export to INI File (FFFTP Compatible)...",
        ["menu.conn.exit"] = "E&xit",
        ["menu.cmd"] = "&Commands",
        ["menu.cmd.upload"] = "Upload (Local -> Host)",
        ["menu.cmd.download"] = "Download (Host -> Local)",
        ["menu.cmd.cancel"] = "Cancel Transfer",
        ["menu.cmd.retry"] = "Retry All Failed Files",
        ["menu.cmd.mkdir"] = "Create New Remote Folder",
        ["menu.view"] = "&View",
        ["menu.view.refresh_all"] = "Refresh All (F5)",
        ["menu.view.open_explorer"] = "Open Local Folder in Explorer",
        ["menu.view.theme_light"] = "Light Mode",
        ["menu.view.theme_dark"] = "Dark Mode",
        ["menu.view.clear_log"] = "Clear Transfer Log",
        ["menu.help"] = "&Help",
        ["menu.help.guide"] = "Quick Guide & Shortcuts",
        ["menu.help.about"] = "About FTPDX ({0})",
        ["theme.light_tip"] = "Switch to Light Mode (Sun)",
        ["theme.dark_tip"] = "Switch to Dark Mode (Moon)",
        ["lang.menu_tip"] = "Switch display language or add a custom language JSON file",
        ["lang.add_file"] = "Add Language File (JSON)...",
        ["lang.export_template"] = "Export Language Template (JSON)...",
        ["lang.open_folder"] = "Open Languages Folder",
        ["lang.reload"] = "Reload Language List",
        ["bar.bookmark"] = "Bookmark:",
        ["bar.bookmark_search_ph"] = "Prefix search (Ctrl+B)",
        ["bar.save"] = "Save",
        ["bar.delete"] = "Delete",
        ["bar.import_ini"] = "Import INI",
        ["bar.export_ini"] = "Export INI",
        ["bar.host"] = "Host:",
        ["bar.host_ph"] = "ftp.example.com",
        ["bar.port"] = "Port:",
        ["bar.user"] = "User:",
        ["bar.user_ph"] = "Username",
        ["bar.pass"] = "Pass:",
        ["bar.pass_ph"] = "Password",
        ["bar.pass_show"] = "Show",
        ["bar.pass_hide"] = "Hide",
        ["bar.encryption"] = "Encryption:",
        ["bar.enc_auto"] = "Auto (Recommended)",
        ["bar.enc_plain"] = "FTP (Plain)",
        ["bar.enc_ftpes"] = "FTPS (Explicit)",
        ["bar.enc_ftpis"] = "FTPS (Implicit)",
        ["menu.conn.sftp_known_hosts"] = "Manage SSH Host &Keys...",
        ["bar.enc_sftp"] = "SFTP (SSH)",
        ["bar.enc_webdav_https"] = "WebDAV (HTTPS)",
        ["bar.enc_webdav_http"] = "WebDAV (HTTP)",
        ["bar.enc_s3"] = "Amazon S3 / Compatible",
        ["bar.host_sftp_ph"] = "sftp.example.com",
        ["bar.host_webdav_ph"] = "dav.example.com",
        ["bar.host_s3"] = "Endpoint:",
        ["bar.host_s3_ph"] = "s3.ap-northeast-1.amazonaws.com",
        ["bar.user_s3"] = "Access Key:",
        ["bar.user_s3_ph"] = "AKIA...",
        ["bar.pass_s3"] = "Secret Key:",
        ["bar.pass_s3_ph"] = "Secret Access Key",
        ["bar.pass_sftp"] = "Pass / Key:",
        ["bar.pass_sftp_ph"] = "Password or key passphrase",
        ["bar.allow_sftp_hostkey"] = "Allow unknown SSH keys",
        ["proto.sftp_key_label"] = "SFTP Private Key:",
        ["proto.sftp_key_ph"] = "Optional (OpenSSH / PEM private key)",
        ["proto.sftp_key_browse"] = "Browse...",
        ["proto.sftp_key_clear"] = "Clear",
        ["proto.sftp_known_hosts"] = "SSH Keys...",
        ["proto.sftp_key_browse_title"] = "Select SFTP Private Key File",
        ["proto.sftp_key_filter"] = "Private Key Files (*.pem;*.key;id_*;*.ppk)|*.pem;*.key;id_*;*.ppk|All Files (*.*)|*.*",
        ["proto.webdav_base_label"] = "WebDAV Base Path:",
        ["proto.webdav_base_ph"] = "/ or /remote.php/dav/files/user",
        ["proto.webdav_hint"] = "(Specify base path for Nextcloud / ownCloud, etc.)",
        ["proto.s3_bucket_label"] = "Bucket:",
        ["proto.s3_bucket_ph"] = "Blank to list all buckets",
        ["proto.s3_region_label"] = "Region:",
        ["proto.s3_path_style"] = "Path-Style (MinIO/R2)",
        ["proto.s3_use_http"] = "HTTP",
        ["proto.s3_token_label"] = "Token:",
        ["proto.s3_token_ph"] = "Optional (STS session token)",
        ["msg.s3_creds_required"] = "Please enter both Access Key and Secret Key to connect to Amazon S3.",
        ["s3.unsupported_keys_skipped_log"] = "[Warning] Excluded {1} unsupported/inaccessible item(s) in {0}: {2} ({3})",
        ["s3.unsupported_keys_skipped_status"] = "⚠ Excluded {0} unsupported/inaccessible item(s): {1}",
        ["sftp.hostkey_confirm_title"] = "Verify SSH Host Key",
        ["sftp.hostkey_confirm_body"] = "You are connecting to this SFTP server for the first time.\n\nHost: {0}:{1}\nAlgorithm: {2}\nSHA-256 Fingerprint:\n  {3}\n\nTrust and save this host key to continue?",
        ["sftp.known_hosts_title"] = "Manage Trusted SSH Host Keys",
        ["sftp.known_hosts_desc"] = "Trusted SFTP server host keys saved by FTPDX. If a server's key legitimately changed after a rebuild, remove the old entry here before reconnecting.",
        ["sftp.col_host"] = "Host",
        ["sftp.col_port"] = "Port",
        ["sftp.col_algo"] = "Algorithm",
        ["sftp.col_fp"] = "SHA-256 Fingerprint",
        ["sftp.known_hosts_remove"] = "Remove Selected Key",
        ["sftp.known_hosts_remove_confirm"] = "Remove trusted host key for {0}:{1}?",
        ["bar.allow_cert"] = "Allow Self-Signed Cert",
        ["bar.connect"] = "Connect",
        ["bar.disconnect"] = "Disconnect",
        ["conn.disconnected"] = "● Disconnected",
        ["conn.connecting"] = "● Connecting / Reconnecting...",
        ["conn.connected"] = "● Connected (Keep-Alive)",
        ["conn.ssl_disconnected"] = "Disconnected",
        ["conn.ssl_connecting"] = "Connecting / Reconnecting...",
        ["conn.ssl_connected"] = "Connected (Keep-Alive)",
        ["conn.ssl_host"] = "Host: {0}",
        ["action.upload"] = "↑ Upload (Local→Host)",
        ["action.download"] = "↓ Download (Host→Local)",
        ["action.download_filtered"] = "↓ Extract DL [{0}] (Host→Local)",
        ["action.cancel"] = "■ Cancel",
        ["action.filter_check"] = "Extract folders only:",
        ["action.filter_ph"] = "e.g. data/images",
        ["action.workers"] = "Workers:",
        ["action.skip_same_size"] = "Skip same-size files",
        ["pane.local_title"] = "Local (PC)",
        ["pane.local_sub"] = "— Source / Destination (Drop folder from Explorer)",
        ["pane.remote_title"] = "Host (Remote)",
        ["pane.remote_sub"] = "— Check to DL (Host→Local) / Drop files here to UP",
        ["pane.up"] = "↑ Up",
        ["pane.browse"] = "Browse...",
        ["pane.refresh"] = "↻ Refresh",
        ["pane.select_all"] = "Select All",
        ["pane.clear_selection"] = "Deselect",
        ["ctx.clear_selection"] = "Clear Selection (Esc)",
        ["ctx.local.delete"] = "Delete (Move to Recycle Bin)... (Delete)",
        ["msg.local_delete_title"] = "Confirm Local Delete (Move to Recycle Bin)",
        ["msg.local_delete_confirm_single"] = "Are you sure you want to delete this item from your local PC (move it to the Recycle Bin)?\n\n{0}",
        ["msg.local_delete_confirm_multi"] = "Are you sure you want to delete {0} selected items from your local PC (move them to the Recycle Bin)?\n\n{1}",
        ["msg.local_delete_failed"] = "Failed to move item to the Recycle Bin:\n{0}",
        ["msg.local_delete_partial"] = "Moved {0} item(s) to the Recycle Bin ({1} failed):\n{2}",
        ["pane.new_folder"] = "+ Folder",
        ["pane.remote_search_ph"] = "Filter list...",
        ["col.name"] = "Name",
        ["col.size"] = "Size",
        ["col.modified"] = "Modified",
        ["col.type"] = "Type",
        ["col.permissions"] = "Permissions",
        ["ctx.remote.chmod"] = "Change Permissions (CHMOD)...",
        ["chmod.title"] = "Change Permissions (CHMOD)",
        ["chmod.target_single"] = "Target: {0}",
        ["chmod.target_multi"] = "Targets: {0} selected item(s)",
        ["chmod.current"] = "Current: {0}",
        ["chmod.unknown"] = "Unknown",
        ["chmod.mixed_or_unknown"] = "Mixed / Unknown (enter mode explicitly)",
        ["chmod.unknown_enter_explicit"] = "Unknown (enter mode explicitly)",
        ["chmod.common_basic_mixed_special"] = "{0} (common basic mode; mixed special bits)",
        ["chmod.confirm_remove_dir_exec_title"] = "Confirm Removing Folder Execute (Search) Permission",
        ["chmod.confirm_remove_dir_exec_body"] = "The specified permission ({0}) removes all execute/search (x) bits from folders.\n\nApplying this to {1} folder(s) may prevent traversing or accessing items inside them.\nDo you want to continue? (Recommended default: No)",
        ["chmod.owner"] = "Owner",
        ["chmod.group"] = "Group",
        ["chmod.others"] = "Others",
        ["chmod.read"] = "Read (4)",
        ["chmod.write"] = "Write (2)",
        ["chmod.exec"] = "Execute (1)",
        ["chmod.numeric_label"] = "Numeric value (000-777 or 4-digit):",
        ["chmod.presets_label"] = "Presets:",
        ["chmod.change_special"] = "Also modify special bits (unchecked preserves each item's SetUID / SetGID / Sticky)",
        ["chmod.setuid"] = "SetUID (4000)",
        ["chmod.setgid"] = "SetGID (2000)",
        ["chmod.sticky"] = "Sticky (1000)",
        ["chmod.skipped_symlinks_note"] = "\n({0} symbolic link(s) were skipped for safety)",
        ["chmod.only_symlinks"] = "All selected items are symbolic links and were excluded from CHMOD for safety.",
        ["chmod.recursive"] = "Apply recursively to subdirectories (including hidden files when supported; symlinks skipped)",
        ["chmod.scope_all"] = "Both files and folders",
        ["chmod.scope_files"] = "Files only",
        ["chmod.scope_dirs"] = "Folders only",
        ["chmod.invalid_mode"] = "Please enter a valid 3-digit (000-777) or 4-digit (0000-7777) octal permission.",
        ["chmod.special_conflict"] = "A 4-digit mode is entered while \"Also modify special bits\" is unchecked.\nEnter a 3-digit mode (e.g. 755) to preserve existing special bits, or check \"Also modify special bits\" to modify them explicitly.",
        ["chmod.err_type_mismatch"] = "Aborted because item type changed (expected: {0}, actual: {1})",
        ["chmod.warn_hidden_unverified"] = "{0}: Server rejected LIST -a, so hidden files/folders (dot-files) could not be verified during recursive CHMOD.",
        ["chmod.warnings_note"] = "\n\n[Warnings ({0})]\n{1}",
        ["chmod.not_supported"] = "The active protocol (e.g. WebDAV / Amazon S3) does not support UNIX CHMOD permissions.",
        ["chmod.done"] = "Changed permissions to {0} ({1}) ({2} item(s) updated).",
        ["chmod.running"] = "Changing permissions (CHMOD)... Click Cancel to stop",
        ["chmod.canceled"] = "Permission update was canceled ({0} applied, {1} uncertain, {2} failed, {3} confirmed unprocessed).",
        ["chmod.unscanned_dirs_note"] = "\n(Unscanned folders: {0} — additional unprocessed items may remain inside)",
        ["chmod.uncertain_note"] = "\n\n[Uncertain / Possibly Applied ({0} item(s))]\nCancellation occurred while waiting for the server reply after sending the request. Please refresh and verify:\n{1}",
        ["chmod.partial"] = "Permission update completed ({0} succeeded, {1} failed):\n{2}",
        ["chmod.failed"] = "Failed to change permissions:\n{0}",
        ["type.parent"] = "Parent",
        ["type.folder"] = "Folder",
        ["type.file"] = "File",
        ["summary.count"] = "Folders: {0:N0} / Files: {1:N0}",
        ["summary.count_checked"] = "Folders: {0:N0} / Files: {1:N0}  (Checked: {2:N0})",
        ["summary.not_connected"] = "Disconnected",
        ["bm.count"] = "({0:N0})",
        ["bm.count_filtered"] = "({0:N0}/{1:N0})",
        ["status.ready"] = "Ready — Connect to a server (Left: Local / Right: Host)",
        ["status.canceling"] = "Canceling... Safely stopping active transfers",
        ["status.scanning"] = "Scanning remote folders... Found: {0:N0} files | Path: {1}",
        ["status.progress"] = "Progress: {0:N0} / {1:N0}  (Done: {2:N0}, Skipped: {3:N0}, Failed: {4:N0}) | Transferred: {5}{6}",
        ["status.speed"] = " | Speed: {0}/s",
        ["status.local_dnd"] = "Local folder set (DL target / UP source): {0}",
        ["status.remote_dnd_ready"] = "Drop to upload into current remote folder: {0}",
        ["log.elevated_dnd_hint"] = "[Info] Running elevated (Administrator); Windows UIPI may block drag-and-drop from a standard Explorer window. Launch FTPDX with normal user privileges for Explorer drag-and-drop.",
        ["status.hint"] = "Ctrl+B: Search Bookmarks | F5: Refresh | Esc: Clear Selection | BackSpace: Up | Delete: Delete | Left D&D: Set Folder | Right D&D: Upload",
        ["tab.log"] = "Transfer Log",
        ["tab.failed"] = "Failed ({0})",
        ["btn.clear_log"] = "Clear Log",
        ["btn.retry_failed"] = "Retry All Failed Files",
        ["col.fail_dir"] = "Dir",
        ["col.fail_path"] = "Remote Path",
        ["col.fail_err"] = "Error",
        ["col.fail_time"] = "Time",
        ["ctx.local.upload"] = "Upload Checked Items (Local→Host)",
        ["ctx.local.explorer"] = "Open in Explorer",
        ["ctx.local.mkdir"] = "Create New Local Folder",
        ["ctx.refresh"] = "Refresh (F5)",
        ["ctx.remote.download"] = "Download Checked Items (Host→Local)",
        ["ctx.remote.mkdir"] = "Create New Remote Folder",
        ["ctx.remote.rename"] = "Rename",
        ["ctx.remote.delete"] = "Delete... (Delete)",
        ["ctx.remote.copy_path"] = "Copy Remote Path",
        ["tip.filter_check"] = "ON: Recursively extract and download only files under matching folder names (e.g. data/images).\nOFF: Download all checked files and folders just like FFFTP.",
        ["tip.filter_text"] = "Target folder names to extract. Separate multiple names with '/' or other invalid filename characters (e.g. data/images/logs).",
        ["tip.workers"] = "Number of concurrent transfer workers (recommended: 4–6).",
        ["tip.skip_same"] = "Skip downloading if a local file with the same name and size already exists (resume support).",
        ["tip.toggle_pass"] = "Show or hide password",
        ["tip.bm_search"] = "Filter bookmarks by prefix (name or host). Press Enter to apply top match, Down Arrow to open list, Esc to clear (Ctrl+B).",
        ["tip.bm_combo"] = "Select a saved bookmark. Supports typing prefix suggestions directly.",
        ["tip.bm_save"] = "Save current connection and filter settings as a bookmark (password encrypted via Windows DPAPI).",
        ["tip.import_ini"] = "Import host settings from an FFFTP or FTPDX INI file.",
        ["tip.export_ini"] = "Export current bookmarks to an FFFTP-compatible INI file for backup or migration.",
        ["tip.encryption"] = "Auto is recommended. Selecting Implicit FTPS automatically suggests port 990.",
        ["tip.local_path"] = "Current local folder path. You can also drag and drop a folder from Explorer.",
        ["tip.local_list"] = "Local file list. Drag and drop any folder from Explorer to set it as your download destination / upload source.",
        ["common.ok"] = "OK",
        ["common.cancel"] = "Cancel",
        ["common.close"] = "Close",
        ["common.skip"] = "Skip",
        ["msg.close_confirm_title"] = "FTPDX - Confirm Exit",
        ["msg.close_confirm"] = "A file transfer is currently in progress. Cancel transfer and exit?",
        ["msg.host_required"] = "Please enter a hostname.",
        ["msg.connect_err_title"] = "FTPDX - Connection Error",
        ["msg.connect_err"] = "Could not connect to the server:\n{0}",
        ["msg.auto_plaintext_fallback_title"] = "Confirm Plaintext FTP Fallback (Security Warning)",
        ["msg.auto_plaintext_fallback_body"] = "Encrypted connection ({0}) failed.\n\nTarget: {1}:{2}\nReason: {3}\n\nSwitching to plaintext (unencrypted) FTP will transmit your username, password, and files without encryption.\nDo you want to allow switching to plaintext FTP and continue? (Recommended default: No)",
        ["msg.transfer_busy"] = "Another transfer is currently running. Please wait until it finishes or cancel it.",
        ["msg.connect_first"] = "Please connect to a server first.",
        ["msg.upload_select_first"] = "Please check files or folders in the left (Local) pane to upload.",
        ["msg.label_download"] = "Download",
        ["msg.label_upload"] = "Upload",
        ["msg.label_retry"] = "Retry",
        ["msg.transfer_canceled"] = "{0} canceled (Done: {1:N0}, Skipped: {2:N0}, Failed: {3:N0} / Elapsed: {4})",
        ["msg.transfer_canceled_remaining"] = "{0} canceled: OK {1:N0} / Skipped {2:N0} / Failed {3:N0} / Unfinished(Retryable) {4:N0} ({5})",
        ["msg.transfer_auth_stopped"] = "{0} stopped: Authentication error (530) (Failed: {1:N0})",
        ["msg.transfer_zero"] = "{0} finished: 0 matching files found (Elapsed: {1})",
        ["msg.transfer_done"] = "{0} complete: Success {1:N0} / Skipped {2:N0} / Failed {3:N0} (Elapsed: {4})",
        ["msg.transfer_err"] = "Transfer error: {0}",
        ["msg.upload_err"] = "Upload error: {0}",
        ["msg.retry_err"] = "Retry error: {0}",
        ["msg.mkdir_local_title"] = "New Local Folder",
        ["msg.mkdir_local_prompt"] = "Enter a name for the new folder:",
        ["msg.mkdir_remote_title"] = "New Remote Folder",
        ["msg.mkdir_remote_prompt"] = "Parent: {0}\nEnter a name for the new folder:",
        ["msg.name_invalid_slash"] = "Folder or file names cannot contain '/' or '\\'.",
        ["msg.mkdir_failed"] = "Failed to create folder:\n{0}",
        ["msg.rename_title"] = "Rename",
        ["msg.rename_prompt"] = "Enter the new name:",
        ["msg.rename_failed"] = "Failed to rename item:\n{0}",
        ["msg.delete_confirm_title"] = "FTPDX - Confirm Delete",
        ["msg.delete_confirm_dir"] = "Delete this remote folder and ALL of its contents?\n\n{0}\n\n* This action cannot be undone.",
        ["msg.delete_confirm_file"] = "Delete this remote file?\n\n{0}\n\n* This action cannot be undone.",
        ["msg.delete_failed"] = "Failed to delete item:\n{0}",
        ["bm.save_err_title"] = "FTPDX - Save Error",
        ["bm.save_failed"] = "Failed to save bookmark:\n{0}",
        ["bm.decrypt_failed_warn"] = "Saved credentials for bookmark \"{0}\" could not be decrypted with the current key.\nPlease check your OS keyring unlock status or master key settings.\n* Existing encrypted data has been preserved untouched. Re-enter your password to connect.",
        ["bm.keyfile_location_notice"] = "Your credential encryption master key is stored in a local key file (0600 permissions) rather than the OS keyring:\n{0}\n\n* On Linux desktops, install `libsecret-tools` (`secret-tool`) to use the OS Secret Service keyring.",
        ["bm.keyfile_location_log"] = "Credential master key is using local key file: {0}",
        ["ini.cancel_import_confirm"] = "Master password entry was canceled ({0:N0} password(s) remain undecrypted).\n\nContinue importing bookmarks without those passwords?\n(Click Cancel to abort the import and leave existing bookmarks untouched.)",
        ["bm.del_confirm_title"] = "FTPDX - Confirm Delete",
        ["bm.del_confirm"] = "Delete bookmark '{0}'?",
        ["bm.del_err_title"] = "FTPDX - Delete Error",
        ["bm.del_failed"] = "Failed to save bookmark deletion:\n{0}",
        ["ini.busy"] = "Cannot import settings while a transfer is in progress.",
        ["ini.open_title"] = "Select FFFTP / FTPDX Settings File (INI) to Import",
        ["ini.file_filter"] = "INI Settings (*.ini)|*.ini|All Files (*.*)|*.*",
        ["ini.err_title"] = "FTPDX - Import Error",
        ["ini.parse_failed"] = "Failed to parse INI file:\n{0}",
        ["ini.no_hosts_title"] = "FTPDX - Import",
        ["ini.no_hosts"] = "No importable host entries were found.\nPlease select an INI file saved from FFFTP (Connection -> Settings -> Save settings to file).",
        ["ini.no_hosts_encrypted_all"] = "This INI file was saved with FFFTP's 'Encrypt all settings with master password' mode (EncryptedOptions / EncryptAll=1), which is not currently supported by FTPDX.\n\nImport was aborted without modifying your existing bookmarks.\nPlease temporarily disable 'Encrypt all settings' in FFFTP, save the INI file again, and re-import.",
        ["ini.encrypted_all_abort"] = "Could not decrypt any host entries from this 'Encrypt all settings' (EncryptedOptions) INI because the master password did not match.\nImport was canceled without modifying your existing bookmarks.",
        ["ini.master_title"] = "Enter FFFTP Master Password",
        ["ini.master_prompt_first"] = "{0} password(s) could not be decrypted with the default key.\nIf FFFTP uses a custom master password, enter it below (or click Skip to continue without those passwords).",
        ["ini.master_prompt_retry"] = "{0} password(s) still could not be decrypted with the entered master password.\nPlease re-enter the correct master password (or click Skip).",
        ["ini.import_done_title"] = "FTPDX - INI Import Complete",
        ["ini.import_done_header"] = "Settings imported successfully (passwords re-encrypted with Windows DPAPI).",
        ["ini.import_done_enc"] = "• Encoding: {0}",
        ["ini.import_done_replace"] = "• Imported (Replaced All): {0:N0}",
        ["ini.import_done_merge"] = "• Added: {0:N0} / Updated: {1:N0}",
        ["ini.import_done_groups"] = "• Group headers skipped: {0:N0}",
        ["ini.import_done_decrypted"] = "• Encrypted passwords decrypted: {0:N0}",
        ["ini.import_done_undecrypted"] = "[Note] {0:N0} password(s) could not be decrypted (please re-enter before connecting):",
        ["ini.import_done_more"] = "  ...and {0:N0} more",
        ["ini.undecrypted_confirm_save"] = "Could not decrypt passwords for {0} host(s):\n{1}\n\nDo you want to continue importing?\n- Same-name bookmarks with identical connection targets (host/port/user/encryption) are kept intact.\n- Same-name rows pointing to a different connection target are imported separately with empty passwords so existing credentials are never sent to another server.\n\nChoose No to cancel without modifying your bookmarks.",
        ["ini.import_failed"] = "An error occurred during import:\n{0}",
        ["ini.export_empty_title"] = "FTPDX - INI Export",
        ["ini.export_empty"] = "No bookmarks available to export.\nPlease save at least one bookmark first.",
        ["ini.save_title"] = "Save as FFFTP-Compatible INI File",
        ["ini.export_done_title"] = "FTPDX - INI Export Complete",
        ["ini.export_no_ftp_only"] = "There are no FTP/FTPS bookmarks to export to FFFTP-compatible INI ({0} SFTP/WebDAV/Amazon S3 bookmarks are not supported by FFFTP INI).\nTo migrate all protocols, copy %APPDATA%\\FTPDX\\bookmarks.json.",
        ["ini.export_skipped_non_ftp"] = "* {0} SFTP / WebDAV / Amazon S3 bookmark(s) were excluded because FFFTP INI only supports FTP/FTPS:\n  {1}\n(To migrate all protocol settings, use %APPDATA%\\FTPDX\\bookmarks.json.)",
        ["ini.export_done_body"] = "Exported {0:N0} bookmark(s) to an FFFTP-compatible INI file.\n\nSaved to:\n{1}\n\n{2}",
        ["ini.export_note_enc"] = "* Passwords are encrypted using AES-256-CBC (0C format).",
        ["ini.export_note_no_pass"] = "* Passwords were excluded from the exported file.",
        ["ini.export_err_title"] = "FTPDX - Export Error",
        ["ini.export_failed"] = "An error occurred during export:\n{0}",
        ["ini.dlg_import_title"] = "Import from INI File (FFFTP / FTPDX)",
        ["ini.dlg_import_summary"] = "File: {0}\nHosts found: {1:N0} / Groups: {2:N0} / Encrypted PWs: {3:N0}\nEncoding: {4}",
        ["ini.dlg_import_merge"] = "Merge into existing bookmarks (overwrite same name) [Recommended]",
        ["ini.dlg_import_replace"] = "Replace all existing bookmarks",
        ["ini.dlg_import_group"] = "Include FFFTP group path in bookmark name (e.g. Group / Host)",
        ["ini.dlg_import_master"] = "Master password (leave blank if default / not set):",
        ["ini.dlg_import_ok"] = "Import",
        ["ini.dlg_export_title"] = "Export to INI File (FFFTP Compatible)",
        ["ini.dlg_export_info"] = "Export {0:N0} bookmark(s) in FFFTP-compatible INI format.\nFTPDX-specific options (folder filter, workers) are preserved as extension keys.",
        ["ini.dlg_export_pass"] = "Include encrypted passwords (AES-256-CBC / 0C format)",
        ["ini.dlg_export_master"] = "Encryption master password (required when including passwords):",
        ["msg.retry_site_mismatch"] = "Blocked retry to prevent cross-server misdelivery: the failed jobs belong to ({0}), but you are currently connected to ({1}).\nReconnect to the original server before retrying.",
        ["preview.scan_errors"] = "\n⚠ Scan errors / excluded items: {0:N0} (see Transfer Log for details)",
        ["ini.dlg_export_weak_compat"] = "Use FFFTP default fixed-key compatibility mode (not recommended for sensitive hosts)",
        ["ini.dlg_export_master_required"] = "Please enter a custom master password when exporting passwords.\n(Only check compatibility mode if you explicitly need FFFTP's well-known default key.)",
        ["ini.dlg_export_default_key_typed"] = "\"DefaultPassword\" is FFFTP's publicly known default fixed key.\nPlease enter a custom secret master password, or explicitly check the FFFTP default-key compatibility option below to proceed.",
        ["ini.dlg_export_master_edge_space"] = "FFFTP's standard password dialog trims leading and trailing ASCII spaces, so a master password starting or ending with an ASCII space cannot be restored in FFFTP.\nPlease remove leading/trailing spaces and try again.",
        ["ini.dlg_export_master_too_long"] = "FFFTP's standard password dialog supports up to 128 UTF-8 bytes for the master password (current input: {0} bytes).\nPlease enter a master password within 128 UTF-8 bytes.",
        ["ini.dlg_export_ok"] = "Choose Destination...",
        ["lang.add_title"] = "Select Language File (JSON) to Add",
        ["lang.file_filter"] = "Language Files (*.json)|*.json|All Files (*.*)|*.*",
        ["lang.added_title"] = "FTPDX - Language Added",
        ["lang.added_body"] = "Language file added and activated.\n\n• Language: {0} ({1})\n• Translated keys: {2:N0} / {3:N0}\n• Saved to: {4}",
        ["lang.add_failed_title"] = "FTPDX - Language Import Error",
        ["lang.add_failed"] = "Failed to load language file:\n{0}",
        ["lang.export_title"] = "Save Language Template (JSON)",
        ["lang.exported_title"] = "FTPDX - Template Exported",
        ["lang.exported_body"] = "Language template exported.\n\nSaved to:\n{0}\n\nTranslate \"code\", \"name\", and the entries under \"strings\", then upload it via the top menu 'Add Language File (JSON)...' to add any new language instantly.",
        ["lang.export_failed"] = "Failed to export language template:\n{0}",
        ["lang.reloaded_log"] = "Reloaded language list ({0} language(s) available)",
        ["help.title"] = "FTPDX Quick Guide",
        ["help.body"] = "[Basic Usage (FFFTP-like & Data-Loss Prevention)]\n• Left pane = Local (PC), Right pane = Host (Remote).\n• Double-click folders to navigate; double-click '..' at the top to go up.\n• Checking items in Local enables ONLY Upload; checking items in Remote enables ONLY Download.\n• Click 'Preview' to inspect top-level folders and files before transferring.\n• Upload asks for start confirmation AND displays an FFFTP-style overwrite confirmation dialog whenever a remote file already exists.\n• Check 'Overwrite without asking in the future' to skip future overwrite prompts (re-enable anytime under Commands → Confirm Before Overwriting on Upload).\n• Download starts immediately without confirmation and automatically disambiguates Windows case-collision filenames to prevent data loss.\n• Drag & drop a folder from Explorer onto the left pane to set your local folder, or onto the right pane to upload after confirmation.\n\n[Pre-Upload Auto-Backup (Overwrite Protection)]\n• Enable 'Pre-Upload Backup' and pick a local folder to automatically download existing remote files in parallel before every upload.\n• Backups are saved under 'Site\\YYYYMMDD_HHMMSS\\remote-path', and uploads abort safely if backup fails or disk space is low.\n\n[Selective Folder Extraction]\n• Enable 'Extract folders only' and enter target folder names separated by '/' or other invalid filename characters (e.g. data/images/logs) to bulk-download only matching subfolders.\n\n[Theme & Multi-Language]\n• Click the Sun / Moon icons in the top-right menu bar to switch between Light and Dark modes.\n• Click the Globe language menu to switch between Japanese, English, or add custom JSON language files.\n• Toggle Windows auto-start anytime under View → Launch automatically when Windows starts.\n\n[FFFTP INI Migration]\n• Use 'Import INI' to migrate hosts from FFFTP (ffftp.ini), or 'Export INI' to move settings to another PC.\n\n[Shortcuts]\n• Ctrl+B: Search Bookmarks | F5: Refresh | BackSpace: Parent Folder | Delete: Delete Remote | Esc: Clear Filter",
        ["menu.cmd.preview"] = "Preview Transfer",
        ["action.preview"] = "Preview",
        ["tip.preview"] = "Preview which folders and files will be uploaded or downloaded (grouped by top-level items) before transferring.",
        ["tip.upload_btn"] = "Enabled when items are checked in the Local (left) pane. Prompts for confirmation before uploading.",
        ["tip.download_btn"] = "Enabled when items are checked in the Remote (right) pane. Starts downloading immediately without confirmation.",
        ["msg.download_select_first"] = "Please check files or folders in the right (Remote) pane to download.",
        ["msg.preview_select_first"] = "Please check items in either the Local (left) or Remote (right) pane to preview.",
        ["msg.upload_confirm_title"] = "FTPDX - Confirm Upload",
        ["msg.upload_confirm_body"] = "Are you sure you want to upload the selected folders and files?\n\nDestination Remote: {0}\n{3}\nSelected Items ({1:N0}):\n{2}",
        ["msg.upload_confirm_more"] = "  ...and {0:N0} more",
        ["msg.upload_confirm_same_dest_warn"] = "\n\n[Warning] {0} item(s) conflict on the same remote destination (only the first item will be uploaded; conflicting item(s) and their contents from other folders will NOT be uploaded and will be listed as failed):\n{1}",
        ["msg.upload_conflict_adopted_tag"] = "[Adopted]",
        ["msg.upload_conflict_skipped_tag"] = "[Conflict - Skipped]",
        ["msg.upload_type_unknown_tag"] = "[Type Unknown]",
        ["msg.confirm_unknown_targets_title"] = "Confirm Resolved Unknown Upload Targets",
        ["msg.confirm_unknown_targets_body"] = "{0} target(s) whose type could not be verified when selected were resolved as follows.\nTo prevent unintended folder-wide uploads, review the scope before continuing:\n\n{1}",
        ["msg.unknown_target_dir_item"] = "[Folder] {0} ({1:N0} files / {2} total)",
        ["msg.unknown_target_file_item"] = "[File] {0} ({1})",
        ["msg.unknown_target_scan_err_suffix"] = "[{0:N0} scan error(s)]",
        ["msg.confirm_unknown_targets_summary"] = "Targets: {0:N0} / Confirmed files to upload: {1:N0} / Total size: {2}",
        ["msg.confirm_unknown_targets_scan_err_warn"] = "Note: {0:N0} scan error(s) occurred (counts reflect only confirmed accessible items).",
        ["preview.title_upload"] = "FTPDX - Upload Preview",
        ["preview.title_download"] = "FTPDX - Download Preview",
        ["preview.summary_upload"] = "Direction: Upload (Local → Remote)\nDestination Remote: {0}\nTop-level items: {1:N0} / Total files: {2:N0} / Total size: {3}",
        ["preview.summary_download"] = "Direction: Download (Remote → Local)\nDestination Local: {0}{1}\nTop-level items: {2:N0} / Total files: {3:N0} (To download: {4:N0} / Skip same-size: {5:N0}) / Total size: {6}",
        ["preview.filter_line"] = "\nFolder filter: [{0}]",
        ["preview.tab_top"] = "Top-Level Summary ({0:N0})",
        ["preview.tab_files"] = "File List ({0:N0})",
        ["preview.col_top_name"] = "Name (Top-Level)",
        ["preview.col_type"] = "Type",
        ["preview.col_files"] = "Files",
        ["preview.col_skip"] = "Skip",
        ["preview.col_size"] = "Total Size",
        ["preview.col_dest"] = "Destination Path",
        ["preview.col_action"] = "Action",
        ["preview.col_src"] = "Source Path",
        ["preview.act_upload"] = "Upload",
        ["preview.act_download"] = "Download",
        ["preview.act_skip"] = "Skip",
        ["preview.truncated_note"] = "* Showing first {0:N0} of {1:N0} files",
        ["preview.btn_run_upload"] = "Upload Now...",
        ["preview.btn_run_download"] = "Download Now",
        ["preview.btn_close"] = "Close",
        ["preview.canceled"] = "Preview scan canceled.",
        ["preview.err"] = "Preview error: {0}",
        ["status.preview_scanning"] = "Scanning for preview... Found: {0:N0} files | Path: {1}",
        ["menu.cmd.confirm_overwrite"] = "Confirm Before Overwriting on Upload",
        ["menu.cmd.upload_backup"] = "Auto-Backup Existing Remote Files Before Upload",
        ["menu.cmd.select_backup_dir"] = "Choose Pre-Upload Backup Folder...",
        ["menu.cmd.open_backup_dir"] = "Open Backup Folder",
        ["menu.cmd.remote_archive_settings"] = "Server-side Old File &Archive Settings...",
        ["menu.cmd.remote_archive_open_trash"] = "Open Server &Trash Folder",
        ["action.remote_archive_label"] = "Server Old:",
        ["action.remote_archive_trash_ph"] = "/.ftpdx_trash",
        ["action.remote_archive_settings"] = "Options...",
        ["action.remote_archive_open_trash"] = "Trash",
        ["remote_archive.mode_off"] = "Off (Do not keep)",
        ["remote_archive.mode_rename"] = "Rename in place (.bak)",
        ["remote_archive.mode_trash"] = "Move to server trash",
        ["remote_archive.confirm_off"] = "Server-side old file archive: OFF (standard overwrite)",
        ["remote_archive.confirm_rename"] = "Server-side old file archive: ON (rename to .timestamp.bak in same folder)",
        ["remote_archive.confirm_trash"] = "Server-side old file archive: ON (move to {0}/timestamp/...)",
        ["remote_archive.trash_invalid"] = "Invalid server trash folder path:\n{0}",
        ["remote_archive.cyclic_blocked"] = "Upload destination ({0}) is inside the server trash folder ({1}). Upload was aborted to prevent recursive archiving.",
        ["remote_archive.dlg_title"] = "Server-side Old File Auto-Archive Settings",
        ["remote_archive.dlg_desc"] = "Before overwriting an existing file during upload, automatically keep the previous version on the server by renaming it or moving it into a trash folder (works over both FTP and FTPS, and can be combined with PC-side backup).",
        ["remote_archive.radio_off"] = "Off (Do not keep old files on the server; standard atomic overwrite only)",
        ["remote_archive.radio_rename"] = "Rename in the same folder (e.g., file.php -> file.php.20261208_195730.bak)",
        ["remote_archive.radio_trash"] = "Move to a server trash folder preserving directory structure",
        ["remote_archive.trash_dir_label"] = "Trash folder:",
        ["remote_archive.reset_default"] = "Reset Default",
        ["remote_archive.preview_off"] = "Preview: Old files will not be kept on the server after commit.",
        ["remote_archive.preview_example"] = "Preview:\n  Original: {0}\n  Archived: {1}",
        ["remote_archive.preview_error"] = "Validation error: {0}",
        ["remote_archive.security_tip"] = "[Security Notice] Appending .bak is NOT an access control. Renaming files inside a public web folder can expose raw PHP/config source code (DB passwords, API keys) for download or allow execution depending on server rules. Also, FTP '/' may map directly to the HTTP web root—always verify that your trash folder is outside the public web root or access-restricted.",
        ["remote_archive.trash_not_created_yet"] = "The server trash folder ({0}) does not exist yet.\nIt will be created automatically the first time an existing file is overwritten with 'Move to server trash' enabled.",
        ["remote_archive.trash_open_err"] = "Could not open server trash folder ({0}):\n{1}",
        ["remote_archive.s3_bucket_required_for_trash"] = "When using 'Move to server trash' on Amazon S3 without a pinned bucket, please specify a trash path that includes the bucket name (e.g., /my-bucket/.ftpdx_trash) or set the Bucket field in the connection bar.\nCurrent path: {0}",
        ["remote_archive.confirm_rename_warn"] = "  * Warning: .bak files inside public web folders may expose raw source code or credentials.",
        ["remote_archive.confirm_trash_warn"] = "  * Notice: Verify that the trash folder is outside the HTTP public web root or access-restricted.",
        ["remote_archive.risk_confirm_title"] = "Server-side Old File Archive — Security Confirmation",
        ["remote_archive.risk_target_unset"] = "(Not connected / target server unset)",
        ["remote_archive.risk_confirm_rename"] = "[Security Warning]\nTarget server: {0}\n\nEnabling 'Rename in place (.bak)' leaves previous files (e.g., config.php.20261208_210600.bak) in the same remote folder.\n\nInside public web directories (httpdocs / public_html), web servers may serve .bak files as plain text—exposing DB credentials, API keys, or source code—or execute them under multi-extension rules.\n\nHave you verified that this is safe for this server and want to enable this mode?",
        ["remote_archive.risk_confirm_trash"] = "[Security Warning]\nTarget server: {0}\nTrash folder: {1}\n\nOn many hosts, FTP root '/' is the same directory as the public HTTP web root, and FTPDX cannot automatically verify HTTP access restrictions.\n\nHave you verified that on this server, the trash folder is outside the public web root or strictly blocked from external HTTP access?",
        ["menu.cmd.pending_recovery"] = "Pending Recovery Manager...",
        ["recovery.title"] = "Pending Recovery Manager (Safe Upload Protection)",
        ["recovery.desc"] = "Remote files currently protected due to an interrupted upload or ambiguous server response. Click 'Inspect Server Status' to compare sizes/timestamps and resolve safely.",
        ["recovery.none"] = "There are no pending recovery entries for the currently connected server.",
        ["recovery.load_err"] = "Failed to load recovery journal:\n{0}",
        ["recovery.connect_prompt"] = "{0:N0} unresolved or manual-review recovery entries were found for ({1}).\nOpen the Pending Recovery Manager now?",
        ["recovery.col_path"] = "Target Remote Path",
        ["recovery.col_state"] = "State",
        ["recovery.col_old"] = "Staged Original (.ftpdxold)",
        ["recovery.col_updated"] = "Updated (UTC)",
        ["recovery.col_note"] = "Notes",
        ["recovery.btn_inspect"] = "Inspect Server Status",
        ["recovery.btn_restore_old"] = "Restore Original (.ftpdxold)",
        ["recovery.btn_keep_main"] = "Keep Current Main (Delete Old)",
        ["recovery.btn_keep_both"] = "Keep Both & Unlock",
        ["recovery.confirm_restore_old"] = "Restore staged original ({0}) back to ({1})?\nIf a current main file exists, it will be replaced.",
        ["recovery.confirm_keep_main"] = "Keep the current main file ({0}) and permanently delete the staged original ({1})?",
        ["recovery.confirm_keep_both"] = "Keep both files on the server and clear the recovery protection lock for ({0})?",
        ["recovery.inspect_hint"] = "* Click 'Inspect Server Status' first to verify live server state before choosing a recovery action.",
        ["recovery.btn_restore_temp"] = "Restore From Temp (.ftpdxtmp)",
        ["recovery.confirm_restore_temp"] = "Restore the size-verified temporary file ({0}) as ({1})?",
        ["recovery.btn_download_cand"] = "Save Candidates Locally...",
        ["recovery.btn_restore_cur"] = "Restore Staged Current (.ftpdxcur)",
        ["recovery.confirm_restore_cur"] = "Restore staged current file ({0}) back to ({1})?",
        ["recovery.download_dir_desc"] = "Select local folder to save recovery candidate files for inspection",
        ["recovery.download_done"] = "Saved {0:N0} recovery candidate file(s) locally for inspection:\n{1}",
        ["recovery.cand_header"] = "Server recovery candidate files (select any item to restore or delete individually):",
        ["recovery.cand_col_kind"] = "Kind",
        ["recovery.cand_col_path"] = "Remote Path",
        ["recovery.cand_col_status"] = "Status",
        ["recovery.cand_col_size"] = "Size",
        ["recovery.cand_col_mod"] = "Modified (UTC)",
        ["recovery.btn_restore_selected"] = "Restore Selected Candidate",
        ["recovery.btn_delete_selected"] = "Delete Selected Auxiliary File",
        ["recovery.btn_keep_all_unlock"] = "Keep All Files & Unlock",
        ["recovery.confirm_restore_selected"] = "Safely restore selected candidate [{0}] ({1}) to ({2})?\n* Any existing main file will be safely preserved as a .ftpdxcur candidate, and no other candidates will be auto-deleted.",
        ["recovery.confirm_delete_selected"] = "Delete ONLY the selected auxiliary candidate [{0}] ({1}) from the server?\n* Main file and other candidates will not be deleted.",
        ["recovery.confirm_keep_main_list"] = "Keep current main file ({0}) and delete ONLY the listed auxiliary files below from the server?\n\n{1}",
        ["recovery.confirm_keep_all_unlock"] = "Unlock ({0}) WITHOUT deleting any file on the server (keeps main, staged originals, history, and temp files intact)?",
        ["recovery.btn_close_all_gone"] = "Finish Recovery & Unlock (None Left)",
        ["recovery.confirm_close_all_gone"] = "Confirmed that neither the main file nor any recovery candidate exists on the server.\nFinish recovery and unlock ({0}) so you can re-upload?",
        ["recovery.busy_close_blocked"] = "A recovery operation is currently running. Please wait until it completes before closing.",
        ["msg.session_changed_abort"] = "Connection or session changed; operation aborted for safety.",
        ["msg.remote_dir_unavailable"] = "Remote directory listing is unavailable or invalid. Please reload the remote directory before transferring.",
        ["action.backup_check"] = "Pre-Upload Backup",
        ["action.backup_ph"] = "Select local backup root folder...",
        ["action.backup_browse"] = "Browse...",
        ["action.backup_open"] = "Open",
        ["tip.backup_check"] = "When enabled, existing files on the server are automatically downloaded to your backup folder before overwriting (upload aborts safely if backup fails).",
        ["tip.backup_dir"] = "Local root folder for pre-upload server backups (organized automatically as Site\\YYYYMMDD_HHMMSS\\remote-path).",
        ["tip.backup_browse"] = "Choose the local folder for pre-upload backups.",
        ["tip.backup_open"] = "Open the configured backup folder in File Explorer.",
        ["backup.browse_desc"] = "Select local root folder for pre-upload automatic backups",
        ["backup.dir_required"] = "Pre-Upload Backup is enabled, but no backup folder is configured.\nPlease choose a local backup folder.",
        ["backup.dir_invalid"] = "The backup folder path is invalid or cannot be created:\n{0}",
        ["backup.low_space"] = "Insufficient free disk space on the backup drive (Free: {0}).\nUpload was aborted safely.",
        ["backup.confirm_on"] = "Pre-Upload Auto-Backup: ON\n  Save to: {0}",
        ["backup.confirm_off"] = "Pre-Upload Auto-Backup: OFF",
        ["backup.preview_on"] = "\nPre-Upload Auto-Backup: ON ({0})",
        ["backup.preview_off"] = "\nPre-Upload Auto-Backup: OFF",
        ["backup.confirm_unset"] = "Pre-Upload Auto-Backup: ON (folder not set yet — will prompt before starting)",
        ["backup.preview_unset"] = "\nPre-Upload Auto-Backup: ON (folder not set yet — will prompt before starting)",
        ["backup.aborted_title"] = "Upload Aborted Safely (Backup Failed)",
        ["backup.aborted_body"] = "Pre-upload backup of existing remote files failed, so the upload was aborted to protect server files.\n\nReason:\n{0}",
        ["backup.aborted_status"] = "Safely aborted: pre-upload backup failed",
        ["backup.done_suffix"] = " / Backed up: {0:N0}",
        ["backup.reconcile_canceled_suffix"] = " / Backup final verification canceled ({0:N0} verified)",
        ["backup.reconcile_unconfirmed_suffix"] = " / Backup final verification pending ({1}: {0:N0} verified)",
        ["action.diff_toggle"] = "Diff View",
        ["action.diff_filter_all"] = "Diff: All",
        ["action.diff_filter_diff"] = "Diffs Only",
        ["action.diff_filter_local"] = "Local Only",
        ["action.diff_filter_remote"] = "Remote Only",
        ["action.diff_filter_updated"] = "Updated Files",
        ["action.diff_filter_incomparable"] = "Incomparable",
        ["action.sync_browse"] = "Sync Browse",
        ["action.show_hidden"] = "Show Hidden",
        ["action.site_protection"] = "Site Env / Protection...",
        ["pane.local_search_ph"] = "Filter local (* ? supported)...",
        ["pane.search_clear"] = "×",
        ["pane.filtered_count"] = "Showing {0:N0} / {1:N0}",
        ["pane.hidden_checked_warn"] = " (Hidden checked: {0:N0})",
        ["pane.hidden_remote_incomplete"] = "* Some hidden files may not be listed depending on server capabilities",
        ["diff.legend_title"] = "Diff Legend:",
        ["diff.status.local_only"] = "Local Only",
        ["diff.status.remote_only"] = "Remote Only",
        ["diff.status.size_diff"] = "Size Diff",
        ["diff.status.time_diff"] = "Time Diff",
        ["diff.status.type_mismatch"] = "Type Mismatch (File/Dir)",
        ["diff.status.match"] = "Size & Time Match (*content unverified)",
        ["diff.status.incomparable"] = "Incomparable",
        ["diff.status.uncompared"] = "Not Compared",
        ["diff.paused_sync_mismatch"] = "* Diff comparison paused because synchronized folders are out of alignment",
        ["diff.not_connected"] = "* Connect to a server to compare local and remote files",
        ["diff.tooltip_match_note"] = "Size and modified timestamp match (exact file content equality is not guaranteed)",
        ["sync.missing_remote"] = "Sync Browse: Counterpart remote folder does not exist (not auto-created): {0}",
        ["sync.missing_local"] = "Sync Browse: Counterpart local folder does not exist (not auto-created): {0}",
        ["sync.out_of_root"] = "Sync Browse: Navigated outside sync root; sync paused ({0})",
        ["sync.enabled_roots"] = "Sync Browse ON (Local root: {0} ↔ Remote root: {1})",
        ["env.unset"] = "Unset",
        ["env.production"] = "Production",
        ["env.staging"] = "Staging / Test",
        ["env.development"] = "Development",
        ["env.other"] = "Other",
        ["protect.normal"] = "Normal Mode",
        ["protect.strict_confirm"] = "Strict Confirmation",
        ["protect.read_only"] = "Read-Only Mode",
        ["ws.unrestricted"] = "No Restriction",
        ["ws.warn"] = "Warn on Out-of-Workspace Upload",
        ["ws.block"] = "Block Out-of-Workspace Upload",
        ["site_dlg.title"] = "Site Environment, Color, Protection & Workspace Settings",
        ["site_dlg.header"] = "Identification & Anti-Misupload Protection for \"{0}\"",
        ["site_dlg.env_label"] = "Environment:",
        ["site_dlg.color_label"] = "Accent Color (#RRGGBB):",
        ["site_dlg.color_reset"] = "Reset to Env Default",
        ["site_dlg.protect_label"] = "Protection Level:",
        ["site_dlg.require_backup"] = "Important Server Guard: Require local pre-upload backup on overwrite",
        ["site_dlg.sync_default"] = "Enable Synchronized Browsing by default on connect",
        ["site_dlg.local_ws_mode"] = "Local Workspace Restriction:",
        ["site_dlg.local_ws_root_hint"] = "Primary workspace folder (bookmark's initial local dir): {0}",
        ["site_dlg.local_ws_extra"] = "Additional allowed local workspace folders (one path per line):",
        ["site_dlg.remote_ws_mode"] = "Remote Root Restriction:",
        ["site_dlg.remote_ws_root_hint"] = "Remote root folder (bookmark's initial remote dir): {0}",
        ["site_dlg.invalid_color"] = "Specify Accent Color as #RRGGBB (e.g., #DC2626) or leave blank.",
        ["site_dlg.save_btn"] = "Apply Settings",
        ["protect.readonly_blocked"] = "Cannot execute \"{1}\" on Read-Only server ({0}).\nChange the protection level under \"Site Env / Protection...\" if needed.",
        ["protect.strict_upload_title"] = "Confirm Upload to {0}",
        ["protect.strict_upload_btn"] = "Upload to {0}",
        ["protect.strict_upload_body"] = "[Upload to {0}]\n\nBookmark: {1}\nEnvironment: {0}\nTarget Host: {2} ({3}:{4})\nUser: {5}\nProtection: {6}\n\nLocal Sources ({7:N0} top-level item(s)):\n{8}\n\nRemote Destination: {9}\nCount/Size Note: {10}\nBackup Status:\n{11}",
        ["protect.strict_count_unscanned"] = "* Exact recursive file count, overwrite count, and total bytes are not yet known before scanning (use Preview for exact counts).",
        ["protect.strict_count_previewed"] = "Planned transfer: {0:N0} file(s) / Total size: {1} (overwrite prompts apply per policy)",
        ["protect.backup_off_warn"] = "⚠ Warning: Local pre-upload backup is OFF for this protected server.",
        ["msg.upload_confirm_backup_on"] = "Local Pre-Upload Backup: ON (Folder: {0})",
        ["protect.backup_required_block"] = "This server ({0}) requires local pre-upload backup on overwrite.\nEnable local upload backup and select a valid backup folder before retrying.",
        ["protect.ws_blocked_title"] = "Out-of-Workspace Upload Blocked",
        ["protect.ws_blocked_body"] = "Upload was blocked by workspace protection for \"{0}\" ({1}).\n\nDetails: {2}\nSample items:\n{3}",
        ["protect.ws_warn_title"] = "Out-of-Workspace Upload Warning",
        ["protect.ws_warn_body"] = "You are uploading files from outside the configured workspace for \"{0}\" ({1}).\nPlease verify you are not uploading another project's files to the wrong server.\n\nDetails: {2}\nSample items:\n{3}\n\nContinue upload anyway?",
        ["protect.strict_mutation_confirm"] = "[{0} — Strict Confirmation]\nServer: {1} ({2})\nAction: {3}\nTarget: {4}\n\nAre you sure you want to proceed?",
        ["preview.hidden_notice"] = "\n* This transfer includes {0:N0} hidden file(s) (e.g., .htaccess / .env), which are still transferred in folder uploads even when hidden in the file list.",
        ["menu.conn.site_protection"] = "Site Env / Protection / Workspace...",
        ["menu.view.diff_toggle"] = "Show File Diff Comparison",
        ["menu.view.sync_browse"] = "Synchronized Browsing",
        ["menu.view.show_hidden"] = "Show Hidden Files & Folders",
        ["backup.reconcile_integrity_failed_suffix"] = " / ⚠ Backup anomaly detected ({1:N0} missing/corrupted, {0:N0} intact)",
        ["recovery.connect_readonly_deferred"] = "This connection ({1}) is in Read-Only mode, so automatic recovery for {0:N0} pending recovery journal entry(ies) was deferred (journals remain safely preserved).\n\nOpen the recovery dialog for read-only inspection and local download?",
        ["recovery.readonly_banner"] = "🔒 Read-Only Mode: Server-modifying recovery actions are disabled (inspection and local download only).",
        ["site_dlg.workspace_root_required"] = "Configure at least one allowed local workspace folder when Local Workspace Restriction is set to Warn or Block.",
        ["backup.reconcile_manifest_incomplete_suffix"] = " / ⚠ Backup manifest incomplete ({1:N0} missing entry(ies), {0:N0} intact)",
        ["site_dlg.remote_ws_root_label"] = "Remote Workspace Root (protection boundary; blank=unset, explicit root=/):",
        ["site_dlg.remote_ws_root_required"] = "Specify a Remote Workspace Root (e.g., /httpdocs or explicit /) when Remote Root Restriction is set to Warn or Block.",
        ["site_dlg.case_mode_label"] = "Filename Case Comparison:",
        ["case_mode.auto"] = "Auto (Recommended)",
        ["case_mode.sensitive"] = "Case-Sensitive",
        ["case_mode.insensitive"] = "Case-Insensitive",
        ["diff.case_badge_sensitive"] = "Compare: Case-Sensitive",
        ["diff.case_badge_insensitive"] = "Compare: Case-Insensitive",
        ["diff.case_badge_estimated_suffix"] = " (Estimated)",
        ["backup.reconcile_manifest_mismatch_suffix"] = " / ⚠ Backup manifest mismatch ({1:N0} mismatched, {0:N0} intact)",
        ["ui.bm_manage"] = "Manage ▾",
        ["ui.transfer_settings_show"] = "Transfer Settings ▾",
        ["ui.transfer_settings_hide"] = "Transfer Settings ▴",
        ["ui.legend_toggle_show"] = "Legend ▾",
        ["ui.legend_toggle_hide"] = "Legend ▴",
        ["ui.log_toggle_show"] = "Log & Failures ▴",
        ["ui.log_toggle_hide"] = "Log & Failures ▾",
        ["ui.summary_backup_on"] = "Pre-Upload Backup: ON",
        ["ui.summary_backup_off"] = "Pre-Upload Backup: OFF",
        ["ui.summary_backup_no_dir"] = "⚠ Pre-Upload Backup: No folder set",
        ["ui.summary_backup_required_warn"] = "⚠ Backup Required (Currently OFF/Unset)",
        ["ui.summary_workers"] = "Workers: {0}",
        ["ui.summary_skip_same_on"] = "Skip Same Size: ON",
        ["ui.summary_skip_same_off"] = "Skip Same Size: OFF",
        ["ui.summary_filter_on"] = "Filter: {0}",
        ["ui.summary_archive_rename"] = "Remote Archive: Rename",
        ["ui.summary_archive_trash"] = "Remote Archive: Trash",
        ["ui.session_backup_required"] = "Backup Required",
        ["ui.session_pending_recovery"] = "⚠ Pending Recovery: {0:N0}",
        ["ui.session_pending_recovery_error"] = "⚠ Recovery Status Unavailable",
        ["fail.detail_title"] = "Transfer Failure Details",
        ["fail.copy_btn"] = "Copy",
        ["fail.copied_status"] = "Failure details copied to clipboard.",
        ["action.auto_turbo"] = "⚡ Auto-Turbo (Adaptive Parallel)",
        ["tip.auto_turbo"] = "Starts safely at 5 workers and automatically ramps up toward the protocol ceiling (32 for FTP/SFTP, 64 for S3/WebDAV). If 421/429 or a connection cap is detected, FTPDX immediately learns and locks onto that server's safe maximum.",
        ["ui.summary_auto_turbo"] = "⚡ Auto-Turbo (Max {0})",
        ["ui.summary_workers_high_warn"] = "⚠ Workers: {0} (High Concurrency)",
        ["warn.high_workers_title"] = "High Concurrency Warning",
        ["warn.high_workers_ftp"] = "You are setting parallel workers to {0} (11 or higher).\n\nMany FTP / FTPS / SFTP servers (shared hosting, ProFTPD, OpenSSH) enforce a 5–10 simultaneous-connection limit per IP; exceeding it can cause 421 errors or temporary IP blocks (Fail2ban).\n\nFor most servers, enabling \"⚡ Auto-Turbo (Adaptive Parallel)\" is recommended. Continue setting {0} workers?",
        ["warn.high_workers_http"] = "You are setting parallel workers to {0} (11 or higher).\n\nAmazon S3 / WebDAV supports up to 64 parallel transfers, though high concurrency may still trigger HTTP 429 rate limits or saturate bandwidth.\n\nContinue setting {0} workers?",
        ["tip.workers_dynamic"] = "Parallel transfer workers (FTP/FTPS/SFTP: max 32; Amazon S3/WebDAV: max 64; 11+ requires caution for server limits)",
        ["status.auto_turbo_active"] = "⚡ Auto-Turbo: {0}x",
        ["status.auto_turbo_learned"] = "⚡ Auto-Turbo: {0}x (Learned Cap)",
        ["menu.cmd.reset_auto_turbo_cap"] = "⚡ Reset Auto-Turbo Learned Caps(&T)",
        ["status.auto_turbo_cap_reset"] = "Auto-Turbo learned per-server concurrency caps have been reset.",
        ["msg.transfer_security_stopped"] = "{0} stopped safely due to security verification rejection (incomplete: {1:N0}): {2}",
        ["msg.transfer_worker_abort_suffix"] = " / ⚠ Aborted: {0}",
        ["ui.failed_badge_alert"] = "⚠ Failed: {0:N0}",
        ["ui.unsaved_protection_tip"] = "Site Env/Protection settings have unsaved changes. Click Save to persist to the bookmark.",
        ["ui.security_flag_cert"] = "⚠ Cert Check Disabled",
        ["ui.security_flag_http"] = "⚠ Plaintext HTTP",
        ["ui.security_flag_key"] = "🔑 SSH Key Set",
        ["menu.view.transfer_settings"] = "Show Transfer Settings Panel",
        ["menu.view.bottom_log"] = "Show Log & Failed List",
        ["site_dlg.tab_env"] = "A. Environment & Color",
        ["site_dlg.tab_protect"] = "B. Server Protection",
        ["site_dlg.tab_workspace"] = "C. Workspace Limits",
        ["site_dlg.tab_compare"] = "D. Compare & Browsing",
        ["site_dlg.add_folder_btn"] = "Browse & Add Folder...",
        ["site_dlg.remove_folder_btn"] = "Remove Selected",
        ["site_dlg.s3_case_locked_note"] = "* Amazon S3 object keys are always case-sensitive by specification (locked).",
        ["site_dlg.apply_unsaved_btn"] = "Apply to Form (Unsaved)",
        ["site_dlg.apply_and_save_btn"] = "Apply & Save Bookmark",
        ["site_dlg.protect_notice"] = "• Strict Confirmation: Shows a dedicated environment-tagged dialog before uploads and remote mutations.\n• Read-Only Mode: Blocks all server modifications in both UI and Core engine, and defers auto-recovery.",
        ["site_dlg.add_current_local_btn"] = "Add Current Local Folder",
        ["site_dlg.set_current_remote_btn"] = "Use Current Remote Path",
        ["status.backing_up"] = "Pre-upload backup: {0:N0}/{1:N0} checked ({2:N0} saved) {3}",
        ["overwrite.title"] = "FTPDX - Confirm File Overwrite",
        ["overwrite.header"] = "A file with the same name already exists on the remote server. Overwrite it?",
        ["overwrite.remote_path"] = "Remote path: {0}",
        ["overwrite.local_info"] = "Source (Local): {0}  /  Modified: {1}",
        ["overwrite.remote_info"] = "Existing (Remote): {0}  /  Modified: {1}",
        ["overwrite.unknown"] = "Unknown",
        ["overwrite.always_check"] = "Overwrite without asking in the future",
        ["overwrite.always_hint"] = "* When checked, future uploads will overwrite without prompting (you can re-enable confirmation anytime via Commands → Confirm Before Overwriting on Upload).",
        ["overwrite.no_metadata_warn"] = "* This server does not provide file size, modified timestamp, or hash metadata, so concurrent updates during confirmation cannot be auto-detected. Verify carefully before proceeding.",
        ["overwrite.btn_overwrite"] = "Overwrite",
        ["overwrite.btn_skip"] = "Skip",
        ["overwrite.btn_skip_all"] = "Skip All",
        ["overwrite.btn_cancel"] = "Cancel Transfer",
        ["msg.name_invalid_dots"] = "'.' and '..' cannot be used as file or folder names.",
        ["msg.rename_exists"] = "Cannot rename because a file or folder with the same name already exists (blocked to prevent accidental overwrite):\n{0}",
        ["menu.view.run_at_startup"] = "Launch automatically when Windows starts",
        ["msg.startup_err"] = "Failed to update Windows startup setting:\n{0}",
    };

    private static readonly object SyncLock = new();
    private static volatile Dictionary<string, LanguagePackEntry> _packs = new(StringComparer.OrdinalIgnoreCase);
    private static volatile string _currentCode = "ja";

    public static string CurrentCode => _currentCode;

    public static string CurrentDisplayName
    {
        get
        {
            var snapshot = _packs;
            var code = _currentCode;
            return snapshot.TryGetValue(code, out var p) ? p.Info.DisplayName : code;
        }
    }

    public static int TotalKeyCount => BuiltInJa.Count;
    internal static IReadOnlyDictionary<string, string> BuiltInJaStrings => BuiltInJa;
    internal static IReadOnlyDictionary<string, string> BuiltInEnStrings => BuiltInEn;

    static LocalizationManager()
    {
        ReloadLanguages();
    }

    public static IReadOnlyList<LanguagePackInfo> GetAvailableLanguages()
    {
        var snapshot = _packs;
        return snapshot.Values
            .Select(v => v.Info)
            .OrderBy(p => p.Code.Equals("ja", StringComparison.OrdinalIgnoreCase) ? 0 :
                          p.Code.Equals("en", StringComparison.OrdinalIgnoreCase) ? 1 : 2)
            .ThenBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// 組込言語＋外部 lang フォルダ（アプリ直下 → ユーザーAppDataの順で上書き）をスレッドセーフに再読込する。
    /// </summary>
    public static void ReloadLanguages()
    {
        lock (SyncLock)
        {
            var nextPacks = new Dictionary<string, LanguagePackEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["ja"] = new LanguagePackEntry(
                    new LanguagePackInfo("ja", "日本語", "salessystem-inc", true, null, BuiltInJa.Count),
                    new Dictionary<string, string>(BuiltInJa, StringComparer.Ordinal)),
                ["en"] = new LanguagePackEntry(
                    new LanguagePackInfo("en", "English", "salessystem-inc", true, null, BuiltInEn.Count),
                    new Dictionary<string, string>(BuiltInEn, StringComparer.Ordinal))
            };

            LoadDirectoryInternal(nextPacks, AppLangDirectory);
            LoadDirectoryInternal(nextPacks, UserLangDirectory);

            _packs = nextPacks;
            if (!nextPacks.ContainsKey(_currentCode))
            {
                _currentCode = "ja";
            }
        }
    }

    private static void LoadDirectoryInternal(Dictionary<string, LanguagePackEntry> targetPacks, string dirPath)
    {
        try
        {
            if (!Directory.Exists(dirPath)) return;
            foreach (string file in Directory.EnumerateFiles(dirPath, "*.json", SearchOption.TopDirectoryOnly))
            {
                TryLoadLanguageFileInternal(targetPacks, file);
            }
        }
        catch
        {
            // 外部フォルダ読込失敗時も組込言語で安全動作
        }
    }

    private static void TryLoadLanguageFileInternal(Dictionary<string, LanguagePackEntry> targetPacks, string filePath)
    {
        try
        {
            var model = ParseLanguageFile(filePath);
            if (model == null || model.Strings == null || model.Strings.Count == 0) return;

            string code = NormalizeCode(model.Code, Path.GetFileNameWithoutExtension(filePath));
            if (string.IsNullOrEmpty(code)) return;

            string name = string.IsNullOrWhiteSpace(model.Name) ? code : model.Name.Trim();
            string author = model.Author?.Trim() ?? "";

            Dictionary<string, string> merged;
            bool isBuiltIn = false;
            if (targetPacks.TryGetValue(code, out var existing))
            {
                merged = new Dictionary<string, string>(existing.Strings, StringComparer.Ordinal);
                isBuiltIn = existing.Info.IsBuiltIn;
            }
            else
            {
                merged = new Dictionary<string, string>(StringComparer.Ordinal);
            }

            int validEntries = 0;
            foreach (var kv in model.Strings)
            {
                if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                {
                    merged[kv.Key.Trim()] = kv.Value;
                    validEntries++;
                }
            }
            if (validEntries == 0) return;

            int matchedKnownKeys = merged.Keys.Count(k => BuiltInJa.ContainsKey(k));
            targetPacks[code] = new LanguagePackEntry(
                new LanguagePackInfo(code, name, author, isBuiltIn, filePath, matchedKnownKeys),
                merged);
        }
        catch
        {
            // 個別の壊れたJSONファイルでアプリ起動を妨げない
        }
    }

    private static LanguageFileModel? ParseLanguageFile(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (fs.Length > MaxLanguageFileBytes)
        {
            throw new InvalidDataException($"Language file exceeds maximum allowed size ({MaxLanguageFileBytes / (1024 * 1024)} MB).");
        }
        using var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string json = sr.ReadToEnd();
        if (string.IsNullOrWhiteSpace(json)) return null;
        var model = JsonSerializer.Deserialize<LanguageFileModel>(json, JsonOptions);
        if (model?.Strings != null && model.Strings.Count > MaxLanguageKeys)
        {
            throw new InvalidDataException($"Language file contains too many keys (max: {MaxLanguageKeys}).");
        }
        return model;
    }

    public static bool SetLanguage(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return false;
        string trimmed = code.Trim();
        var snapshot = _packs;
        if (snapshot.TryGetValue(trimmed, out var pack))
        {
            _currentCode = pack.Info.Code;
            return true;
        }
        return false;
    }

    public static string T(string key)
    {
        var snapshot = _packs;
        var code = _currentCode;
        if (snapshot.TryGetValue(code, out var cur) && cur.Strings.TryGetValue(key, out var val))
            return val;
        if (BuiltInEn.TryGetValue(key, out var enVal))
            return enVal;
        if (BuiltInJa.TryGetValue(key, out var jaVal))
            return jaVal;
        return key;
    }

    public static string T(string key, params object[] args)
    {
        string fmt = T(key);
        if (args == null || args.Length == 0) return fmt;
        try
        {
            return string.Format(fmt, args);
        }
        catch
        {
            return fmt;
        }
    }

    /// <summary>
    /// 外部の JSON 言語ファイルを検証して %AppData%\FTPDX\lang\ へ取り込み、即時利用可能にする。
    /// </summary>
    public static LanguageImportResult ImportLanguageFile(string sourcePath)
    {
        var model = ParseLanguageFile(sourcePath)
            ?? throw new InvalidDataException("Invalid JSON language file.");

        if (model.Strings == null || model.Strings.Count == 0)
        {
            throw new InvalidDataException("The \"strings\" object must contain at least one key.");
        }

        string code = NormalizeCode(model.Code, Path.GetFileNameWithoutExtension(sourcePath));
        if (string.IsNullOrEmpty(code))
        {
            throw new InvalidDataException("Invalid language \"code\". Use letters, numbers, '-' or '_' (e.g. ko, zh-CN, fr).");
        }

        model.Code = code;
        if (string.IsNullOrWhiteSpace(model.Name))
        {
            model.Name = code;
        }

        Directory.CreateDirectory(UserLangDirectory);
        string fullUserLangRoot = Path.GetFullPath(UserLangDirectory);
        string rootWithSep = fullUserLangRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullUserLangRoot
            : fullUserLangRoot + Path.DirectorySeparatorChar;
        string destPath = Path.GetFullPath(Path.Combine(fullUserLangRoot, $"{code}.json"));
        if (!destPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Invalid destination path for language file.");
        }
        string tmpPath = $"{destPath}.{Guid.NewGuid():N}.ftpdxtmp";
        try
        {
            string normalizedJson = JsonSerializer.Serialize(model, JsonOptions);
            File.WriteAllText(tmpPath, normalizedJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, destPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }

        ReloadLanguages();
        SetLanguage(code);
        var snapshot = _packs;
        var pack = snapshot[_currentCode].Info;
        return new LanguageImportResult(pack, TotalKeyCount, destPath);
    }

    /// <summary>
    /// 翻訳用のベース JSON テンプレートを出力する（既定は英語ベース）。
    /// </summary>
    public static void ExportTemplate(string destPath, string baseCode = "en")
    {
        var baseDict = baseCode.Equals("ja", StringComparison.OrdinalIgnoreCase)
            ? BuiltInJa
            : BuiltInEn;

        var template = new LanguageFileModel
        {
            Code = "xx-XX",
            Name = "Your Language Name",
            Author = "Your Name",
            Version = "1.5.5",
            Strings = new Dictionary<string, string>(baseDict, StringComparer.Ordinal)
        };

        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        string tmpPath = $"{destPath}.{Guid.NewGuid():N}.ftpdxtmp";
        try
        {
            string json = JsonSerializer.Serialize(template, JsonOptions);
            File.WriteAllText(tmpPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tmpPath, destPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            throw;
        }
    }

    private static string NormalizeCode(string? rawCode, string fallbackFileName)
    {
        string candidate = string.IsNullOrWhiteSpace(rawCode) ? fallbackFileName : rawCode.Trim();
        if (!ValidCodeRegex.IsMatch(candidate)) return "";
        if (ReservedDeviceNames.Contains(candidate)) return "";
        return candidate;
    }

    private sealed record LanguagePackEntry(LanguagePackInfo Info, Dictionary<string, string> Strings);
}
