// DefaultScripts.cs — Built-in workflow preset scripts (v3 Rhai).
// Port of src/acp-module/workers/workflowPresets.ts + workflowMigrate.ts
// constants (DEFAULT_CHAIN_SCRIPT / DEFAULT_SCRIPT_TEMPLATE, verbatim).

namespace ChatACP.WorkerServer.Core.Workflow;

public static class DefaultScripts
{
    /// <summary>内置 default-chain 槽位稳定 id（设计文档 §7）。</summary>
    public const string BuiltinDefaultChainId = "builtin:default-chain";
    public const string BuiltinDefaultChainPresetId = "default-chain";
    public const string BuiltinDefaultChainName = "链条（设计→实现→审查）";
    public const string DefaultWorkflowName = "未命名工作流";

    /// <summary>新建工作流的初始脚本模板（workflowMigrate.ts DEFAULT_SCRIPT_TEMPLATE）。</summary>
    public const string DefaultScriptTemplate = @"let meta = #{
    name: ""my-workflow"",
    description: ""描述这个工作流做什么"",
};

// agent(prompt, #{duty: ""designer""}) 调用已有 worker
// duty 必填：designer / developer / reviewer
// 缺 duty 的调用返回 ()（跳过）；失败返回 success:false（数据）
// parallel([...]) 并行派发（同 duty 自动串行）
// complete(value) 结束工作流
// pause(kind, msg) / await_user(kind, msg) 暂停（面板 Resume）

phase(""设计"");
let d = agent(""分析需求："" + args.input, #{ duty: ""designer"" });

phase(""实现"");
let impl = agent(""实现方案"", #{ duty: ""developer"" });

phase(""审查"");
let rev = agent(""审查代码"", #{ duty: ""reviewer"" });

complete(#{ designer: d, developer: impl, reviewer: rev });
";

    /// <summary>内置 default-chain 脚本（workflowMigrate.ts DEFAULT_CHAIN_SCRIPT，逐字）。</summary>
    public const string DefaultChainScript = @"let meta = #{
    name: ""default-chain"",
    description: ""设计→实现→审查链条"",
    phases: [
        #{ title: ""设计"" },
        #{ title: ""实现"" },
        #{ title: ""审查"" },
    ],
};

fn trimmed(s) {
    if type_of(s) == ""string"" { s.trim(); s } else { """" }
}

let input = if args == () { """" } else { if args.input == () { """" } else { args.input } };
let last_export = ();
let last_text = ();

// --- step 1 designer ---
phase(""设计"");
let p = ""[workflow:default-chain · step:1 designer]\n"";
p += input;
let r = agent(p, #{ duty: ""designer"", label: ""s1"" });
if r != () && !r.success {
    throw ""步骤 1 designer 失败："" + if r.last_error == () { ""见 worker 会话"" } else { to_string(r.last_error) };
}
if r != () {
    last_export = r.export_path;
    last_text = r.output;
}

// --- step 2 developer ---
phase(""实现"");
p = ""[workflow:default-chain · step:2 developer]\n"";
p += input;
if last_export != () { p += ""\n上一步结果见 "" + last_export; }
else if last_text != () { p += ""\n上一步结果（内联）:\n"" + trimmed(last_text); }
r = agent(p, #{ duty: ""developer"", label: ""s2"" });
if r != () && !r.success {
    throw ""步骤 2 developer 失败："" + if r.last_error == () { ""见 worker 会话"" } else { to_string(r.last_error) };
}
if r != () {
    last_export = r.export_path;
    last_text = r.output;
}

// --- step 3 reviewer ---
phase(""审查"");
p = ""[workflow:default-chain · step:3 reviewer]\n"";
p += input;
if last_export != () { p += ""\n上一步结果见 "" + last_export; }
else if last_text != () { p += ""\n上一步结果（内联）:\n"" + trimmed(last_text); }
r = agent(p, #{ duty: ""reviewer"", label: ""s3"" });
if r != () && !r.success {
    throw ""步骤 3 reviewer 失败："" + if r.last_error == () { ""见 worker 会话"" } else { to_string(r.last_error) };
}

complete(#{ last_export: last_export, last_text: last_text });
";
}
