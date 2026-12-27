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
    /// v2.6.38 (P2-02): 復旧保留確認ダイアログのような複合一覧画面において、利用可能な縦幅に応じて
    /// 「保留一覧」「復旧候補一覧」「詳細表示」の3領域へ比例配分し、高 DPI (1280x720@200%等) でも
    /// 復旧候補一覧の高さが 0 に潰れない最小保証高さを確保しつつ、広画面では快適な既存比率を維持する。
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

        // 狭縦幅・高DPI環境: 実利用可能高 usable を過大見積もりせず 40% / 38% / 22% で比例配分する
        int detailH = Math.Min(desiredDetail, (int)Math.Round(usable * 0.22));
        int candH = Math.Min(desiredCand, (int)Math.Round(usable * 0.38));
        int entriesH = Math.Max(0, usable - candH - detailH);
        return (entriesH, candH, detailH);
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
    public static RecoveryPaneLayoutPlan ComputeRecoveryPaneLayout(
        int availableBodyHeight,
        int headerAndChromeHeight,
        double scale = 1.0)
    {
        double s = scale > 0.5 ? scale : 1.0;
        int usable = Math.Max(0, availableBodyHeight - Math.Max(0, headerAndChromeHeight));
        int minPracticalEntries = (int)Math.Round(72 * s);
        int minPracticalCandidates = (int)Math.Round(72 * s);
        int minPracticalDetail = (int)Math.Round(54 * s);
        int minThreePaneTotal = minPracticalEntries + minPracticalCandidates + minPracticalDetail;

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
        return new RecoveryPaneLayoutPlan(
            UseCompactTabbedMode: false,
            EntriesHeight: eH,
            CandidatesHeight: cH,
            DetailHeight: dH);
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
}
