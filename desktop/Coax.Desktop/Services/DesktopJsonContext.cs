using System.Text.Json.Serialization;
using Coax.Desktop.Services;

namespace Coax.Desktop;

/// <summary>
/// NativeAOT 的 System.Text.Json 源生成上下文。
/// 反射式序列化在 AOT 下会触发 IL2026/IL3050，且运行期抛异常；这里按落盘格式逐类型生成。
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(LayoutState))]
internal partial class LayoutJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(TerminalRestoreState))]
internal partial class TerminalRestoreJsonContext : JsonSerializerContext;

/// <summary>单实例转发报文（命名策略保持 Record 属性名，两个进程同版本互通）。</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(Program.ForwardRequest))]
internal partial class ProgramJsonContext : JsonSerializerContext;
