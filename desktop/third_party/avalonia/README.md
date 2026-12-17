# 本地 Avalonia 12.1.4.1（样式系统内存补丁）

`Avalonia.12.1.4.1.nupkg` 是官方 `Avalonia 12.1.4` 包换入补丁版 `lib/net10.0/Avalonia.Base.dll`
后重新打包、并把包版本改成 `12.1.4.1` 的本地源包。仓库根的 `NuGet.config` 用
`packageSourceMapping` 把包 id `Avalonia` 强制指向本目录，避免静默回退到官方未打补丁的包。

## 为什么包版本是 12.1.4.1

官方包与补丁包内容不同但版本号相同的话，NuGet 会按 id+version 命中全局缓存
（`~/.nuget/packages/avalonia/12.1.4`）：机器上只要装过官方 12.1.4，restore 就会因
`packages.lock.json` 的 contentHash 不一致报 `NU1403`。改成 `12.1.4.1` 后两个包在缓存里各自
独立，任何机器 clone 后直接 `build.ps1` 即可，不需要清缓存或预检。

`12.1.4.1` 只存在于本目录的本地源；生态包的依赖都是 `>= 12.1.4` 区间约束
（`Avalonia.Desktop` / `Avalonia.Skia` / `Semi.Avalonia` / `Iciclecreek` 已实测），
干净包目录 restore 解析结果为零警告，程序集版本仍是 `12.1.4.0`，二进制兼容。

## 为什么需要

Avalonia 12.1.4 的 `TypeNameAndClassSelector.Evaluate(subscribe: true)` 对「类型匹配」的每条
普通类样式都会 `new StyleClassActivator(...)` 并返回匹配（类不存在也建帧），`StyleBase.Attach`
再为含 `{DynamicResource}` 的 setter 逐控件建 `StyleInstance` / `DynamicResourceExpression`。
实测一个 `TextBlock` 命中 238 条同类样式、真正拥有的类只有 0–1 个：整机常驻
`StyleInstance` 563k / 63 MB、`DynamicResourceExpression` 575k / 78 MB、样式系统约占堆 76%。

补丁内容（唯一改动）：

- 新增 `src/Avalonia.Base/Styling/StyleSettings.cs`：`DeferClassOnlyStyles` 开关，默认 `false`
  （保持 Avalonia 原语义；本仓库在 `App.Initialize` 里显式开启）。
- `src/Avalonia.Base/Styling/TypeNameAndClassSelector.cs`：开关开启时，顶层「具体类型或 `:is(...)` +
  普通类」选择器在 `subscribe` 阶段不建激活器；类匹配才附加 setter，并把控件标记为「类变化后需要重跑样式」。
  伪类（`:pointerover` 等）与嵌套选择器保持原语义。
- `src/Avalonia.Base/StyledElement.cs`：`Classes` 变化时对已样式化控件重跑一次 `InvalidateStyles` + `ApplyStyling`。

关闭开关时 Avalonia 自己的 `Avalonia.Base.UnitTests` 全绿（3,108 个用例，0 失败），
说明补丁对默认语义无影响；开启后的行为差异与验证见补丁文档。

补丁原文：`2026-12-17-defer-class-styles.patch`（与本目录同放，便于一起升级）。

## 来源

- 官方包：`Avalonia 12.1.4`（nuget.org），nuspec 记录的源码提交
  `2d79ba55fae1b1e71c69f93a668080c9029e6a31`（`refs/heads/release/12.1.4`）。
- 补丁版 `Avalonia.Base.dll`：上述提交 + 补丁，`Release/net10.0` 编译。
  SHA256 `737C105FCF4225C2D2847093F7B98FE393CEFA0841FD321E267BAA1D0CC47469`。
- 本地包 `Avalonia.12.1.4.1.nupkg`：官方 nupkg 内替换 `lib/net10.0` 与 `ref/net10.0` 两份
  `Avalonia.Base.dll`，把 nuspec 的 `<version>` 改为 `12.1.4.1`，去掉 `.signature.p7s` 后重打包。
  SHA256 `1945A5ED918BCC93CDFFE319142F27EC0D887D02E9B1CE144DE58654EBF76C9E`。

## 重建步骤

```powershell
git clone --depth 1 --branch 12.1.4 https://github.com/AvaloniaUI/Avalonia.git D:\SDK\Avalonia-12.1.4
git -C D:\SDK\Avalonia-12.1.4 submodule update --init --recursive --depth 1
git -C D:\SDK\Avalonia-12.1.4 apply D:\SDK\COAX-dev2\desktop\third_party\avalonia\2026-12-17-defer-class-styles.patch
dotnet build D:\SDK\Avalonia-12.1.4\src\Avalonia.Base\Avalonia.Base.csproj -c Release -f net10.0 `
  -p:UseSharedCompilation=false -p:AvsSkipBuildingLegacyTargetFrameworks=True
# 解开官方 Avalonia.12.1.4.nupkg，把 lib/net10.0/Avalonia.Base.dll 与
# ref/net10.0/Avalonia.Base.dll 都替换成补丁版（只换 lib 会因引用程序集缺 StyleSettings 而编译失败），
# 删除 .signature.p7s，把 nuspec 版本改成 12.1.4.1，再按根目录条目重新 zip 成
# Avalonia.12.1.4.1.nupkg
dotnet restore desktop\Coax.Desktop\Coax.Desktop.csproj --force-evaluate   # 更新 packages.lock.json 的 contentHash
```

`packages.lock.json` 里的 `contentHash` 必须与本地包一致；换包后要跑一次 `--force-evaluate` 并提交锁文件。
AOT 链路（`desktop/publish-aot.ps1`）用自己的 `artifacts\aot-lock` 锁文件，不读这里的 IL 锁。

## 升级 Avalonia

`git apply` 已验证补丁可干净应用到 `12.2.2`（4 个 hunk，仅行偏移）。升级时把上面流程里的
`12.1.4` 换成目标版本，包版本用 `<目标版本>.1`（例如 `12.2.2.1`），并同步改
`Coax.Desktop.csproj` 的一处引用与 lock 文件。补丁若与新版冲突，只需重新对齐这 3 个文件。

长期方案是把补丁提交给 Avalonia 上游；合并后删掉本地包与 `NuGet.config`，改回官方版本。
