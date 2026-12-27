using System.ComponentModel.DataAnnotations;

namespace SpheneShared.Models;

/// <summary>One device-addressed HPKE copy of a sealed message; opaque to the server - only routing/provenance metadata.</summary>
public class ChatMessageCipher
{
    public Guid MessageId { get; set; }
    public ChatMessage Message { get; set; }

    /// <summary>Participant (sender or recipient) this copy decrypts for.</summary>
    [MaxLength(10)]
    public string ForUID { get; set; }
    [MaxLength(64)]
    public string ForDeviceId { get; set; }

    /// <summary>
    /// Installation that produced the seal and the key the recipient authenticates against -
    /// pinned at write time so history stays verifiable after rotation.
    /// </summary>
    [MaxLength(10)]
    public string SealerUID { get; set; }
    [MaxLength(64)]
    public string SealerDeviceId { get; set; }
    public byte[] SealerPublicKey { get; set; }

    /// <summary>HPKE v1 envelope: version byte || DHKEM enc || AEAD ct||tag.</summary>
    public byte[] Blob { get; set; }
}
