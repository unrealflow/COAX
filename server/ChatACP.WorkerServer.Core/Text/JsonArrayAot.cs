using System.Text.Json.Nodes;

namespace ChatACP.WorkerServer.Core.Text;

/// <summary>
/// NativeAOT 友好的 <see cref="JsonArray"/> 写入入口。
/// <c>JsonArray.Add&lt;T&gt;(T)</c> 带有 RequiresDynamicCode/RequiresUnreferencedCode：
/// 泛型重载会为任意类型创建 <see cref="JsonValue"/>，AOT 下无法生成对应代码。
/// 这里按已知 CLR 基元类型拆成具体重载，节点直接走 <c>Add(JsonNode?)</c> 非泛型重载。
/// </summary>
public static class JsonArrayAot
{
    public static void AddNode(this JsonArray array, JsonNode? node) => array.Add(node);

    public static void AddValue(this JsonArray array, string? value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, int value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, long value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, bool value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, double value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, float value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, decimal value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, DateTime value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, DateTimeOffset value) => array.Add((JsonNode?)JsonValue.Create(value));

    public static void AddValue(this JsonArray array, Guid value) => array.Add((JsonNode?)JsonValue.Create(value));
}
