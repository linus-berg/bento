using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;

namespace Bento.Api.Oci;

/// <summary>
///   A sha256 content digest (<c>sha256:&lt;64 hex&gt;</c>), stored in 32
///   bytes. sha256 is the only algorithm the registries and tools in use
///   write; others are rejected rather than half supported.
/// </summary>
public readonly struct Digest : IEquatable<Digest>, IComparable<Digest> {
  public const string C_PREFIX = "sha256:";
  public const int C_BYTES = 32;

  private readonly ulong a_;
  private readonly ulong b_;
  private readonly ulong c_;
  private readonly ulong d_;

  private Digest(ReadOnlySpan<byte> bytes) {
    a_ = BinaryPrimitives.ReadUInt64BigEndian(bytes);
    b_ = BinaryPrimitives.ReadUInt64BigEndian(bytes[8..]);
    c_ = BinaryPrimitives.ReadUInt64BigEndian(bytes[16..]);
    d_ = BinaryPrimitives.ReadUInt64BigEndian(bytes[24..]);
  }

  /// <summary>The 64 lower case hex digits.</summary>
  public string Hex {
    get {
      Span<byte> bytes = stackalloc byte[C_BYTES];
      WriteTo(bytes);
      return Convert.ToHexStringLower(bytes);
    }
  }

  public static Digest FromBytes(ReadOnlySpan<byte> bytes) {
    if (bytes.Length != C_BYTES) {
      throw new ArgumentException("A sha256 digest has 32 bytes");
    }

    return new Digest(bytes);
  }

  /// <summary>The digest of some content.</summary>
  public static Digest Compute(ReadOnlySpan<byte> content) {
    Span<byte> hash = stackalloc byte[C_BYTES];
    SHA256.HashData(content, hash);
    return new Digest(hash);
  }

  public static Digest FromHash(IncrementalHash hash) {
    Span<byte> bytes = stackalloc byte[C_BYTES];
    hash.GetHashAndReset(bytes);
    return new Digest(bytes);
  }

  /// <summary>
  ///   Parses <c>sha256:&lt;hex&gt;</c> (lower case hex, as the spec
  ///   requires for registries).
  /// </summary>
  public static bool TryParse([NotNullWhen(true)] string? text,
                              out Digest digest) {
    digest = default;
    if (text == null ||
        text.Length != C_PREFIX.Length + 2 * C_BYTES ||
        !text.StartsWith(C_PREFIX, StringComparison.Ordinal)) {
      return false;
    }

    Span<byte> bytes = stackalloc byte[C_BYTES];
    ReadOnlySpan<char> hex = text.AsSpan(C_PREFIX.Length);
    for (int i = 0; i < hex.Length; i++) {
      if (hex[i] is not (>= '0' and <= '9' or >= 'a' and <= 'f')) {
        return false;
      }
    }

    if (Convert.FromHexString(hex, bytes, out _, out _) !=
        System.Buffers.OperationStatus.Done) {
      return false;
    }

    digest = new Digest(bytes);
    return true;
  }

  public static Digest Parse(string text) {
    return TryParse(text, out Digest digest)
             ? digest
             : throw new FormatException($"'{text}' is not a sha256 digest");
  }

  /// <summary>
  ///   Whether text looks like a digest of any algorithm
  ///   (<c>algorithm:encoded</c>), as opposed to a tag.
  /// </summary>
  public static bool LooksLikeDigest(string text) {
    return text.Contains(':');
  }

  public void WriteTo(Span<byte> destination) {
    BinaryPrimitives.WriteUInt64BigEndian(destination, a_);
    BinaryPrimitives.WriteUInt64BigEndian(destination[8..], b_);
    BinaryPrimitives.WriteUInt64BigEndian(destination[16..], c_);
    BinaryPrimitives.WriteUInt64BigEndian(destination[24..], d_);
  }

  public byte[] ToBytes() {
    byte[] bytes = new byte[C_BYTES];
    WriteTo(bytes);
    return bytes;
  }

  public override string ToString() {
    return C_PREFIX + Hex;
  }

  public bool Equals(Digest other) {
    return a_ == other.a_ && b_ == other.b_ && c_ == other.c_ && d_ == other.d_;
  }

  public override bool Equals(object? obj) {
    return obj is Digest other && Equals(other);
  }

  public override int GetHashCode() {
    // The bytes are uniformly distributed already.
    return (int)a_ ^ (int)(a_ >> 32);
  }

  /// <summary>Same order as the hex strings (byte order).</summary>
  public int CompareTo(Digest other) {
    int result = a_.CompareTo(other.a_);
    if (result != 0) {
      return result;
    }

    result = b_.CompareTo(other.b_);
    if (result != 0) {
      return result;
    }

    result = c_.CompareTo(other.c_);
    return result != 0 ? result : d_.CompareTo(other.d_);
  }

  public static bool operator ==(Digest left, Digest right) {
    return left.Equals(right);
  }

  public static bool operator !=(Digest left, Digest right) {
    return !left.Equals(right);
  }
}