using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

/// <summary>Links a member to a staff role - assignees count as staff without moderator powers; several jobs union their permission flags.</summary>
public class SyncshellCommunityStaffAssignment
{
    [Key]
    public long Id { get; set; }

    [MaxLength(40)]
    public string GroupGID { get; set; } = string.Empty;
    public Group Group { get; set; } = null!;

    [MaxLength(40)]
    public string UserUID { get; set; } = string.Empty;

    public long RoleId { get; set; }
}
