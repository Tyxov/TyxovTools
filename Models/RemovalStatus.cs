namespace TyxovTools.Models;

public enum RemovalStatus
{
    /// <summary>Can be removed by the user at their discretion.</summary>
    Optional,

    /// <summary>Removal not advised — no valid uninstall path, suspicious command, or unknown origin.</summary>
    NotRecommended,

    /// <summary>Must not be removed — Windows/system/driver/security component.</summary>
    ProtectedSystemComponent
}
