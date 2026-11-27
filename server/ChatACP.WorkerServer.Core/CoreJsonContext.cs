using System.Text.Json.Serialization;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Core;

/// <summary>
/// NativeAOT 的 System.Text.Json 源生成上下文（Web 命名策略 = camelCase，与原 JsonOpts 一致）。
/// 反射式序列化在 AOT 下会触发 IL2026/IL3050 且运行期抛异常，这里按类型静态生成元数据。
/// </summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(WorkerMessageRecord))]
[JsonSerializable(typeof(List<WorkerMessageRecord>))]
[JsonSerializable(typeof(WorkerListItem))]
[JsonSerializable(typeof(List<WorkerListItem>))]
[JsonSerializable(typeof(WorkerSessionInfo))]
[JsonSerializable(typeof(List<WorkerSessionInfo>))]
[JsonSerializable(typeof(WorkerDutyInfo))]
[JsonSerializable(typeof(List<WorkerDutyInfo>))]
internal partial class CoreWebJsonContext : JsonSerializerContext;

/// <summary>默认命名策略（PascalCase）的上下文：通知持久化等既有磁盘格式保持不变。</summary>
[JsonSerializable(typeof(WorkerCompletionNotice))]
internal partial class CoreJsonContext : JsonSerializerContext;
