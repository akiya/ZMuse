namespace MDPlayer.Driver.ZMS.nise68;

/// <summary>
/// 68000 レジスタ状態のスナップショット（巻き戻しシーク用）。
/// </summary>
public readonly record struct RegisterSnapshot(
    uint[] D,
    uint[] A,
    uint PC,
    uint USP,
    uint SSP,
    ushort SR,
    ushort SRbk);
