using System;

namespace FTPDX;

/// <summary>
/// v1.1.0: Windows (WinForms) と macOS / Linux (Avalonia UI) で完全に同一の配色を共有するための OS 非依存テーマパレット。
/// </summary>
public sealed record ThemePalette(
    string Name,
    string BgWindowHex,
    string BgPanelHex,
    string BgSubPanelHex,
    string BgPaneBannerHex,
    string BgInputHex,
    string BgListHex,
    string TextPrimaryHex,
    string TextSecondaryHex,
    string AccentPrimaryHex,
    string AccentSuccessHex,
    string AccentDangerHex,
    string AccentWarningHex,
    string BorderColorHex,
    string ButtonBgHex,
    string ButtonHoverHex)
{
    public bool IsDark => string.Equals(Name, "Dark", StringComparison.OrdinalIgnoreCase);

    public static readonly ThemePalette Light = new(
        Name: "Light",
        BgWindowHex: "#F0F4F9",
        BgPanelHex: "#FFFFFF",
        BgSubPanelHex: "#F6F8FC",
        BgPaneBannerHex: "#E8F0FC",
        BgInputHex: "#FFFFFF",
        BgListHex: "#FFFFFF",
        TextPrimaryHex: "#161E2E",
        TextSecondaryHex: "#58667C",
        AccentPrimaryHex: "#2563EB",
        AccentSuccessHex: "#16A34A",
        AccentDangerHex: "#DC2626",
        AccentWarningHex: "#D97706",
        BorderColorHex: "#CBD5E1",
        ButtonBgHex: "#F4F7FB",
        ButtonHoverHex: "#E2EAF5");

    public static readonly ThemePalette Dark = new(
        Name: "Dark",
        BgWindowHex: "#14161C",
        BgPanelHex: "#1D2029",
        BgSubPanelHex: "#232731",
        BgPaneBannerHex: "#262D3E",
        BgInputHex: "#2B2F3B",
        BgListHex: "#191C23",
        TextPrimaryHex: "#ECF0F6",
        TextSecondaryHex: "#9CA6B6",
        AccentPrimaryHex: "#3B82F6",
        AccentSuccessHex: "#22C55E",
        AccentDangerHex: "#EF4444",
        AccentWarningHex: "#F59E0B",
        BorderColorHex: "#383E4D",
        ButtonBgHex: "#303644",
        ButtonHoverHex: "#3F4759");

    public static ThemePalette FromName(string? name)
        => string.Equals(name, "Dark", StringComparison.OrdinalIgnoreCase) ? Dark : Light;

    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) return "";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024L * 1024) return $"{bytes / 1024.0:0.0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024):0.00} MB";
        return $"{bytes / (1024.0 * 1024 * 1024):0.00} GB";
    }
}

/// <summary>
/// v2.6.32 (P2-03): 画面の作業領域 (WorkingArea)・拡大率・ウィンドウ枠を考慮して算出された
/// 安全なダイアログ初期サイズ・最小サイズ・最大サイズ。
/// </summary>
public readonly record struct DialogLayoutBounds(
    double Width,
    double Height,
    double MinWidth,
    double MinHeight,
    double MaxWidth,
    double MaxHeight);

/// <summary>
/// v2.6.32 (P2-03 / P2-06): Windows (WinForms) と macOS / Linux (Avalonia) および
/// Windows インストーラー間で共通使用する、画面有効領域クランプ計算ポリシー。
/// ・どの解像度・DPI 拡大率 (100%〜250%+) でも Width/Height/MinWidth/MinHeight/MaxWidth/MaxHeight が
///   必ず作業領域内に収まり、Min <= Initial <= Max <= WorkArea の不変条件を保証する。
/// </summary>
public static class DialogLayoutPolicy
{
    public static DialogLayoutBounds ComputeClampedDialogBounds(
        double desiredWidth,
        double desiredHeight,
        double desiredMinWidth,
        double desiredMinHeight,
        double workAreaWidth,
        double workAreaHeight,
        double marginWidth = 32.0,
        double marginHeight = 32.0,
        double absoluteMinWidth = 280.0,
        double absoluteMinHeight = 160.0)
    {
        double safeWorkW = workAreaWidth > 0 ? workAreaWidth : 1280.0;
        double safeWorkH = workAreaHeight > 0 ? workAreaHeight : 720.0;

        double maxW = Math.Max(180.0, safeWorkW - Math.Max(0.0, marginWidth));
        double maxH = Math.Max(140.0, safeWorkH - Math.Max(0.0, marginHeight));
        maxW = Math.Min(maxW, safeWorkW);
        maxH = Math.Min(maxH, safeWorkH);

        double floorW = Math.Min(Math.Max(180.0, absoluteMinWidth), maxW);
        double floorH = Math.Min(Math.Max(140.0, absoluteMinHeight), maxH);

        double clampedW = Math.Clamp(desiredWidth > 0 ? desiredWidth : floorW, floorW, maxW);
        double clampedH = Math.Clamp(desiredHeight > 0 ? desiredHeight : floorH, floorH, maxH);

        double reqMinW = desiredMinWidth > 0 ? desiredMinWidth : Math.Min(desiredWidth, floorW);
        double reqMinH = desiredMinHeight > 0 ? desiredMinHeight : Math.Min(desiredHeight, floorH);

        double minW = Math.Clamp(reqMinW, floorW, clampedW);
        double minH = Math.Clamp(reqMinH, floorH, clampedH);

        return new DialogLayoutBounds(
            Width: Math.Round(clampedW),
            Height: Math.Round(clampedH),
            MinWidth: Math.Round(minW),
            MinHeight: Math.Round(minH),
            MaxWidth: Math.Round(maxW),
            MaxHeight: Math.Round(maxH));
    }

    /// <summary>
    /// Avalonia 向け: 物理ピクセルの作業領域とスクリーン拡大率 (Scaling) から論理 DIP 座標の安全な境界を算出する。
    /// </summary>
    public static DialogLayoutBounds ComputeAvaloniaLogicalBounds(
        double desiredLogicalWidth,
        double desiredLogicalHeight,
        double desiredMinLogicalWidth,
        double desiredMinLogicalHeight,
        int physicalWorkAreaWidth,
        int physicalWorkAreaHeight,
        double scaling,
        double marginLogicalWidth = 28.0,
        double marginLogicalHeight = 44.0)
    {
        double effScale = scaling > 0.1 ? scaling : 1.0;
        double logicalWorkW = physicalWorkAreaWidth / effScale;
        double logicalWorkH = physicalWorkAreaHeight / effScale;
        return ComputeClampedDialogBounds(
            desiredLogicalWidth,
            desiredLogicalHeight,
            desiredMinLogicalWidth,
            desiredMinLogicalHeight,
            logicalWorkW,
            logicalWorkH,
            marginWidth: marginLogicalWidth,
            marginHeight: marginLogicalHeight);
    }

    /// <summary>
    /// WinForms 向け: 現在のモニター作業領域 (px) と非クライアント枠 (タイトルバー・境界線) を差し引いて
    /// クライアント領域の初期サイズ・最小サイズ・最大サイズを算出する。
    /// </summary>
    public static (int ClientWidth, int ClientHeight, int MinOuterWidth, int MinOuterHeight, int MaxOuterWidth, int MaxOuterHeight)
        ComputeWinFormsClampedBounds(
            int desiredClientWidth,
            int desiredClientHeight,
            int desiredMinClientWidth,
            int desiredMinClientHeight,
            int workAreaWidth,
            int workAreaHeight,
            int nonClientWidth = 16,
            int nonClientHeight = 39,
            int marginPx = 24)
    {
        int ncW = Math.Max(0, nonClientWidth);
        int ncH = Math.Max(0, nonClientHeight);
        var outer = ComputeClampedDialogBounds(
            desiredClientWidth + ncW,
            desiredClientHeight + ncH,
            desiredMinClientWidth + ncW,
            desiredMinClientHeight + ncH,
            workAreaWidth,
            workAreaHeight,
            marginWidth: marginPx,
            marginHeight: marginPx,
            absoluteMinWidth: 260 + ncW,
            absoluteMinHeight: 150 + ncH);

        int maxOuterW = Math.Max(180, (int)outer.MaxWidth);
        int maxOuterH = Math.Max(140, (int)outer.MaxHeight);
        int minOuterW = Math.Clamp((int)outer.MinWidth, 180, maxOuterW);
        int minOuterH = Math.Clamp((int)outer.MinHeight, 140, maxOuterH);
        int clientW = Math.Max(160, Math.Clamp((int)outer.Width, minOuterW, maxOuterW) - ncW);
        int clientH = Math.Max(100, Math.Clamp((int)outer.Height, minOuterH, maxOuterH) - ncH);

        return (clientW, clientH, minOuterW, minOuterH, maxOuterW, maxOuterH);
    }

    /// <summary>
    /// v2.6.35 (P2-02): 所属モニターの作業領域・DPI/拡大率の同一性を比較し、
    /// 同一 DPI の別解像度モニターへの移動やタスクバー／解像度変更時のみ再クランプを実行するための判定。
    /// </summary>
    /// <summary>
    /// v2.6.38 / v2.6.43 (P2-01): 復旧保留確認ダイアログの3領域（保留一覧・復旧候補一覧・詳細表示）の
    /// 高さを算出する。3領域の合計実用最低高 (72+72+54=198 * scale) 以上ある通常表示域では
    /// まず各領域の最低高を確実に確保し、余剰領域のみを既存比率 (40%/38%/22%) で配分することで、
    /// 通常表示と判定された際にいずれの領域も最低高を下回らないことを保証する。
    /// </summary>
    public static (int EntriesHeight, int CandidatesHeight, int DetailHeight) ComputeResponsiveRecoveryPaneHeights(
        int availableBodyHeight,
        int headerAndChromeHeight,
        double scale = 1.0)
    {
        double s = scale > 0.5 ? scale : 1.0;
        int usable = Math.Max(0, availableBodyHeight - Math.Max(0, headerAndChromeHeight));
        if (usable <= 0)
        {
            return (0, 0, 0);
        }
        int desiredCand = (int)Math.Round(145 * s);
        int desiredDetail = (int)Math.Round(82 * s);
        int desiredEntries = (int)Math.Round(170 * s);

        if (usable >= desiredEntries + desiredCand + desiredDetail)
        {
            return (usable - desiredCand - desiredDetail, desiredCand, desiredDetail);
        }

        int minEntries = (int)Math.Round(72 * s);
        int minCand = (int)Math.Round(72 * s);
        int minDetail = (int)Math.Round(54 * s);
        int minTotal = minEntries + minCand + minDetail;

        if (usable >= minTotal)
        {
            // v2.6.43 (P2-01): 最低高さを先に確保し、余剰領域を既存比率 (40%/38%/22%) で配分する
            int surplus = usable - minTotal;
            int addDetail = Math.Min(Math.Max(0, desiredDetail - minDetail), (int)Math.Round(surplus * 0.22));
            int addCand = Math.Min(Math.Max(0, desiredCand - minCand), (int)Math.Round(surplus * 0.38));
            int detailH = minDetail + addDetail;
            int candH = minCand + addCand;
            int entriesH = usable - candH - detailH;
            return (entriesH, candH, detailH);
        }

        // minTotal 未満（呼び出し元がコンパクト表示へ移行しない直接呼び出し向けフォールバック）
        int fallbackDetailH = Math.Min(desiredDetail, (int)Math.Round(usable * 0.22));
        int fallbackCandH = Math.Min(desiredCand, (int)Math.Round(usable * 0.38));
        int fallbackEntriesH = Math.Max(0, usable - fallbackCandH - fallbackDetailH);
        return (fallbackEntriesH, fallbackCandH, fallbackDetailH);
    }

    public static bool HasMonitorOrWorkAreaChanged(
        DialogMonitorSignature? previous,
        DialogMonitorSignature current)
        => !previous.HasValue || previous.Value != current;
}

/// <summary>
/// v2.6.35 (P2-02): ダイアログが属するモニターの作業領域と拡大率 (100%=100, 150%=150 等) を表す値型。
/// </summary>
public readonly record struct DialogMonitorSignature(
    int WorkAreaLeft,
    int WorkAreaTop,
    int WorkAreaWidth,
    int WorkAreaHeight,
    int ScalePercent);

/// <summary>
/// v2.6.41 (P2-02): 復旧保留確認画面の通常3領域表示と極小画面向けコンパクトタブ切替表示の判定結果。
/// </summary>
public readonly record struct RecoveryPaneLayoutPlan(
    bool UseCompactTabbedMode,
    int EntriesHeight,
    int CandidatesHeight,
    int DetailHeight);

/// <summary>
/// v2.6.41 (P2-02 / P2-03): 復旧保留確認のコンパクトレイアウト判定および一覧選択と全文詳細欄の同期ロジック。
/// Windows (WinForms) と macOS / Linux (Avalonia) で共有し、Core 回帰テストで直接検証可能にする。
/// </summary>
public static class RecoveryAndDetailLayoutHelper
{
    /// <summary>
    /// 3領域（保留一覧・復旧候補一覧・詳細表示）のそれぞれに実用的な最小高さを確保できる場合は通常表示、
    /// 確保できない極小画面／高 DPI 環境（例: 1280x720@200%・250%）のみコンパクトタブ切替表示を返す。
    /// </summary>
    public static (int MinEntries, int MinCandidates, int MinDetail, int MinTotal) GetPracticalMinimumRecoveryHeights(double scale = 1.0)
    {
        double s = scale > 0.5 ? scale : 1.0;
        int minEntries = (int)Math.Round(72 * s);
        int minCand = (int)Math.Round(72 * s);
        int minDetail = (int)Math.Round(54 * s);
        return (minEntries, minCand, minDetail, minEntries + minCand + minDetail);
    }

    public static RecoveryPaneLayoutPlan ComputeRecoveryPaneLayout(
        int availableBodyHeight,
        int headerAndChromeHeight,
        double scale = 1.0)
    {
        double s = scale > 0.5 ? scale : 1.0;
        int usable = Math.Max(0, availableBodyHeight - Math.Max(0, headerAndChromeHeight));
        var (minEntries, minCand, minDetail, minThreePaneTotal) = GetPracticalMinimumRecoveryHeights(s);

        if (usable < minThreePaneTotal)
        {
            return new RecoveryPaneLayoutPlan(
                UseCompactTabbedMode: true,
                EntriesHeight: usable,
                CandidatesHeight: usable,
                DetailHeight: usable);
        }

        var (eH, cH, dH) = DialogLayoutPolicy.ComputeResponsiveRecoveryPaneHeights(
            availableBodyHeight, headerAndChromeHeight, s);
        // 念のため配分後の各領域個別高さも最低実用高さを満たすことを検証する
        if (eH < minEntries || cH < minCand || dH < minDetail)
        {
            return new RecoveryPaneLayoutPlan(
                UseCompactTabbedMode: true,
                EntriesHeight: usable,
                CandidatesHeight: usable,
                DetailHeight: usable);
        }

        return new RecoveryPaneLayoutPlan(
            UseCompactTabbedMode: false,
            EntriesHeight: eH,
            CandidatesHeight: cH,
            DetailHeight: dH);
    }

    /// <summary>
    /// v2.6.43 (P2-01): Avalonia 版復旧保留確認画面向けに、タブ本体高さ・上部説明・警告文・選択行詳細・
    /// フッター操作領域の実高さ（およびコンパクト表示中の警告／詳細テキスト長からの推定高さ）を反映し、
    /// ヒステリシス付きで通常 3 領域表示とコンパクトサブタブ表示を安定判定する。
    /// </summary>
    public static RecoveryPaneLayoutPlan ComputeAvaloniaRecoveryPaneLayout(
        double windowHeight,
        double tabContentHeight,
        double descHeight,
        double footerHeight,
        double measuredWarningHeight,
        double measuredDetailHeight,
        bool isDetailVisible,
        string? warningText,
        double availableContentWidth,
        bool currentlyCompact,
        double scale = 1.0,
        bool measuredLayoutIsCurrent = true)
    {
        double s = scale > 0.5 ? scale : 1.0;
        double safeDescH = descHeight > 0 ? descHeight : 52.0;
        double safeFooterH = footerHeight > 0 ? footerHeight : 48.0;
        // タブヘッダー・ルート余白 (~60 DIP) を差し引いたタブ内利用可能高さ
        double effectiveTabBodyH = tabContentHeight > 20.0
            ? tabContentHeight
            : Math.Max(0.0, windowHeight - safeDescH - safeFooterH - 64.0);

        // v2.6.45 (P2-01): 警告文や詳細欄の変更直後 (measuredLayoutIsCurrent == false) は
        // 変更前の古い Bounds.Height を採用せず最新テキストからの推定高さを優先し、
        // レイアウト計測完了後 (measuredLayoutIsCurrent == true) に実測 Bounds.Height で確定する。
        double estimatedWarnH = EstimateWrappedTextHeightDip(warningText, availableContentWidth, minHeight: 24.0, maxHeight: 84.0);
        double warnH;
        if (!measuredLayoutIsCurrent)
        {
            warnH = estimatedWarnH;
        }
        else if (currentlyCompact)
        {
            warnH = Math.Max(measuredWarningHeight > 12.0 ? Math.Min(84.0, measuredWarningHeight) : 0.0, estimatedWarnH);
        }
        else
        {
            warnH = Math.Clamp(measuredWarningHeight > 12.0 ? measuredWarningHeight : estimatedWarnH, 24.0, 84.0);
        }

        double detailStripH = isDetailVisible
            ? Math.Clamp((measuredLayoutIsCurrent && measuredDetailHeight > 12.0) ? measuredDetailHeight : 36.0, 28.0, 48.0) + 6.0
            : 0.0;

        // GridSplitter(4) + 上下余白(12) + 警告欄の実高 + 詳細欄の実高 (ただし最低 detail 枠 54 DIP を考慮)
        double nonListChromeH = 16.0 + Math.Max(54.0, warnH) + detailStripH;
        // 境界付近での頻繁なフリッカーを防ぐ 12 DIP ヒステリシス (コンパクト→通常復帰時のみ +12 DIP 余裕を要求)
        double hysteresis = currentlyCompact ? 12.0 : 0.0;
        int minListPairH = (int)Math.Round((72.0 + 72.0) * s);
        int remainingForTwoLists = (int)Math.Floor(effectiveTabBodyH - nonListChromeH);

        if (remainingForTwoLists < minListPairH + (int)Math.Round(hysteresis))
        {
            int singlePaneH = Math.Max(0, (int)Math.Floor(effectiveTabBodyH));
            return new RecoveryPaneLayoutPlan(
                UseCompactTabbedMode: true,
                EntriesHeight: singlePaneH,
                CandidatesHeight: singlePaneH,
                DetailHeight: singlePaneH);
        }

        int halfH = remainingForTwoLists / 2;
        return new RecoveryPaneLayoutPlan(
            UseCompactTabbedMode: false,
            EntriesHeight: remainingForTwoLists - halfH,
            CandidatesHeight: halfH,
            DetailHeight: (int)Math.Round(Math.Max(54.0, warnH) + detailStripH));
    }

    internal static double EstimateWrappedTextHeightDip(string? text, double availableWidthDip, double minHeight, double maxHeight)
    {
        if (string.IsNullOrWhiteSpace(text)) return minHeight;
        double safeW = availableWidthDip > 120.0 ? availableWidthDip : 480.0;
        double charsPerLine = Math.Max(16.0, safeW / 9.5);
        int totalLines = 0;
        foreach (string rawLine in text.Replace("\r\n", "\n").Split('\n'))
        {
            int len = 0;
            foreach (char ch in rawLine)
            {
                len += ch > 0x7F ? 2 : 1; // 全角を幅2相当で概算
            }
            totalLines += Math.Max(1, (int)Math.Ceiling(len / charsPerLine));
        }
        double est = totalLines * 19.0 + 10.0;
        return Math.Clamp(est, minHeight, maxHeight);
    }

    /// <summary>
    /// v2.6.43 (P2-02): 非同期再検証完了時に、結果が現在選択中のエントリ ID と一致するか判定する。
    /// 不一致の場合はキャッシュのみ更新し、画面上の復旧候補・警告・詳細を上書きしない。
    /// </summary>
    public static bool ShouldApplyAsyncInspectionResultToView(string? inspectedEntryId, string? currentSelectedEntryId)
        => !string.IsNullOrWhiteSpace(inspectedEntryId) &&
           !string.IsNullOrWhiteSpace(currentSelectedEntryId) &&
           string.Equals(inspectedEntryId, currentSelectedEntryId, StringComparison.Ordinal);

    /// <summary>
    /// v2.6.43 (P2-02): 復旧一覧の再読み込み後、以前選択していたエントリ ID が残存していれば同一 ID の
    /// インデックスを返し、消失していれば先頭 (空なら -1) を返す。
    /// </summary>
    public static int ResolveReloadSelectedEntryIndex(IReadOnlyList<string> newEntryIds, string? previousSelectedEntryId)
    {
        if (newEntryIds == null || newEntryIds.Count == 0) return -1;
        if (!string.IsNullOrWhiteSpace(previousSelectedEntryId))
        {
            for (int i = 0; i < newEntryIds.Count; i++)
            {
                if (string.Equals(newEntryIds[i], previousSelectedEntryId, StringComparison.Ordinal))
                    return i;
            }
        }
        return 0;
    }

    /// <summary>
    /// v2.6.43 (P2-02): コンパクトサブタブのアクティブタブと選択状態に応じて表示すべき詳細テキストを決定する。
    /// </summary>
    public static (bool IsVisible, string Text) ResolveCompactPendingRecoveryDetail(
        int activeCompactSubTabIndex,
        bool preferCandidate,
        string? selectedEntryDetail,
        string? selectedCandidateDetail)
    {
        bool effectivePreferCand = activeCompactSubTabIndex switch
        {
            0 => false, // 保留一覧サブタブ
            1 => true,  // 復旧候補サブタブ
            _ => preferCandidate
        };
        return ResolvePendingRecoveryDetail(effectivePreferCand, selectedEntryDetail, selectedCandidateDetail);
    }

    /// <summary>
    /// v2.6.41 (P2-03): 選択行全文詳細欄の表示状態を一元決定する。
    /// 選択がない場合や一覧が空になった場合は必ず IsVisible=false・Text="" を返し、古いファイル詳細の残留を防ぐ。
    /// </summary>
    public static (bool IsVisible, string Text) ResolveDetailStripState(string? activeDetailText)
    {
        if (string.IsNullOrWhiteSpace(activeDetailText))
        {
            return (false, "");
        }
        return (true, activeDetailText.Trim());
    }

    /// <summary>
    /// 復旧保留一覧と復旧候補一覧の共有詳細欄について、最後に選択されたアクティブ一覧を優先しつつ、
    /// 選択解除・一覧クリア・復旧完了時は確実に非表示へ戻す。
    /// </summary>
    public static (bool IsVisible, string Text) ResolvePendingRecoveryDetail(
        bool preferCandidate,
        string? selectedEntryDetail,
        string? selectedCandidateDetail)
    {
        if (preferCandidate && !string.IsNullOrWhiteSpace(selectedCandidateDetail))
            return (true, selectedCandidateDetail.Trim());
        if (!string.IsNullOrWhiteSpace(selectedEntryDetail))
            return (true, selectedEntryDetail.Trim());
        if (!string.IsNullOrWhiteSpace(selectedCandidateDetail))
            return (true, selectedCandidateDetail.Trim());
        return (false, "");
    }

    /// <summary>
    /// v2.6.45 (P2-02): 個別再検証が失敗した際、対象エントリ ID の古い検証キャッシュを確実に無効化する。
    /// </summary>
    public static bool InvalidateInspectionCacheOnSingleFailure<TStatus>(
        IDictionary<string, TStatus> liveStatusCache,
        string? failedEntryId)
    {
        if (liveStatusCache == null || string.IsNullOrWhiteSpace(failedEntryId)) return false;
        return liveStatusCache.Remove(failedEntryId);
    }

    /// <summary>
    /// v2.6.45 (P2-02): 一括再検証が失敗または部分失敗した際、最新検証に成功していない
    /// 対象エントリ ID の古い検証キャッシュをすべて無効化する。
    /// </summary>
    public static int InvalidateInspectionCacheOnBatchFailure<TStatus>(
        IDictionary<string, TStatus> liveStatusCache,
        IEnumerable<string> targetEntryIds,
        IReadOnlySet<string>? verifiedEntryIds = null)
    {
        if (liveStatusCache == null || targetEntryIds == null) return 0;
        int removed = 0;
        foreach (string id in targetEntryIds)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (verifiedEntryIds != null && verifiedEntryIds.Contains(id)) continue;
            if (liveStatusCache.Remove(id)) removed++;
        }
        return removed;
    }

    /// <summary>
    /// v2.7.0 (GUI P2-02): 復元・削除・本ファイル採用・ロック解除・対象なしクローズ・一括自動復旧の失敗時に、
    /// 影響対象の古い検証キャッシュを即座に無効化し、現在選択中の画面を未検証へ同期したうえで
    /// 部分成功後の最新ジャーナル再読み込みを実行する（再読み込み失敗時も旧キャッシュ復活を防止）。
    /// </summary>
    public static async Task<bool> InvalidateAndRefreshAfterRecoveryFailureCoreAsync<TStatus>(
        IDictionary<string, TStatus> liveStatusCache,
        IReadOnlyCollection<string>? affectedEntryIds,
        bool invalidateAllOnBatch,
        Func<string?> getCurrentSelectedEntryId,
        Action clearCurrentViewAndDisableActions,
        Func<Task> reloadEntriesAsync,
        Action<Exception> onReloadFailed)
    {
        if (invalidateAllOnBatch)
        {
            if (affectedEntryIds != null && affectedEntryIds.Count > 0)
                InvalidateInspectionCacheOnBatchFailure(liveStatusCache, affectedEntryIds);
            else
                liveStatusCache.Clear();
        }
        else if (affectedEntryIds != null)
        {
            foreach (string id in affectedEntryIds)
                InvalidateInspectionCacheOnSingleFailure(liveStatusCache, id);
        }

        string? curSelId = getCurrentSelectedEntryId();
        bool currentSelectionAffected = invalidateAllOnBatch
            ? (curSelId == null || !liveStatusCache.ContainsKey(curSelId))
            : (curSelId != null && affectedEntryIds != null &&
               affectedEntryIds.Any(id => ShouldApplyAsyncInspectionResultToView(id, curSelId)));

        if (currentSelectionAffected)
        {
            clearCurrentViewAndDisableActions();
        }

        try
        {
            await reloadEntriesAsync();
            return true;
        }
        catch (Exception reloadEx)
        {
            string? postSelId = getCurrentSelectedEntryId();
            bool postAffected = invalidateAllOnBatch
                ? (postSelId == null || !liveStatusCache.ContainsKey(postSelId))
                : (postSelId != null && affectedEntryIds != null &&
                   affectedEntryIds.Any(id => ShouldApplyAsyncInspectionResultToView(id, postSelId)));
            if (postAffected)
            {
                clearCurrentViewAndDisableActions();
            }
            onReloadFailed(reloadEx);
            return false;
        }
    }
}
