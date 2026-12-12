using System.Text.Json.Serialization;

namespace Coax.Desktop.ViewModels;

/// <summary>
/// <see cref="RowSnapshot"/> 的编译期序列化元数据：压缩检查点与持久日志共用它，
/// AOT / trim 下不走反射与运行时代码生成（避免 IL2026 / IL3050）。
/// </summary>
[JsonSourceGenerationOptions(WriteIndented = false)]
[JsonSerializable(typeof(RowSnapshot))]
internal sealed partial class RowSnapshotJsonContext : JsonSerializerContext
{
}
