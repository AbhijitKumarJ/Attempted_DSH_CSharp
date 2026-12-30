using System.Text.Json;

namespace Dsh.Ptc.Runtime;

/// <summary>
/// Immutable stored image value carried by PTC bindings, ported from
/// <c>@deepseek-ai/dsh-ptc-runtime/image</c>.
/// </summary>
public sealed record PtcImage(string Path, string AttachmentId, string MediaType);

/// <summary>
/// Immutable structured binding value with host-authored inspection text, ported from
/// <c>@deepseek-ai/dsh-ptc-runtime/inspectable-value</c>.
/// </summary>
public sealed record PtcInspectableValue(JsonElement Value, string Text);
