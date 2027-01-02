using System.Text.Json.Serialization;
using ChatACP.WorkerServer.Core.Workers;

namespace ChatACP.WorkerServer.Core;

/// <summary>
/// 默认命名策略（PascalCase）的上下文：通知持久化等既有磁盘格式保持不变。
/// NativeAOT 下反射式序列化会触发 IL2026/IL3050，这里按类型静态生成元数据。
/// </summary>
[JsonSerializable(typeof(WorkerCompletionNotice))]
internal partial class CoreJsonContext : JsonSerializerContext;
