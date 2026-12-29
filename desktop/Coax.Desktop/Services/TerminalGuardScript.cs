namespace Coax.Desktop.Services;

/// <summary>
/// PowerShell 侧的预执行语义门禁（第一层）：用 PSReadLine 的 <c>CommandValidationHandler</c>
/// 在回车提交前检查解析后的 AST，命中即 <c>throw</c>，命令不会进入执行，也不产生任何审批弹窗。
/// <para>
/// 判定只依赖语言事实：命令名是 <c>Remove-Item</c> 或别名时，操作数是只读自动变量、<c>~</c>、
/// <c>$env:USERPROFILE</c>、<c>%USERPROFILE%</c>、<c>C:\Users</c> 或盘符根；同一提交里给只读
/// 自动变量赋值也直接拒绝（默认 <c>Continue</c> 下赋值失败不终止，变量仍指向原值）。
/// </para>
/// <para>
/// PSReadLine 默认把 Enter 绑在 <c>AcceptLine</c> 上，不跑校验处理；脚本因此显式把 Enter 绑到
/// <c>ValidateAndAcceptLine</c>。用户原有的校验处理会在本门禁之前先执行。
/// </para>
/// </summary>
public static class TerminalGuardScript
{
    private static readonly string Template = """
        $global:__coaxRoVars = @(__COAX_VARS__)
        $global:__coaxDeleteNames = @(__COAX_DELETE__)
        $global:__coaxGuardPrev = $null
        try { $global:__coaxGuardPrev = (Get-PSReadLineOption).CommandValidationHandler } catch { }
        try {
            Set-PSReadLineOption -CommandValidationHandler {
                param($__coaxAst)
                if ($global:__coaxGuardPrev -is [scriptblock]) { & $global:__coaxGuardPrev $__coaxAst }
                elseif ($global:__coaxGuardPrev) { $global:__coaxGuardPrev.Invoke($__coaxAst) }
                $__coaxName = $__coaxAst.GetCommandName()
                if (-not $__coaxName) { return }
                $__coaxRoot = $__coaxAst
                while ($__coaxRoot.Parent) { $__coaxRoot = $__coaxRoot.Parent }
                $__coaxAssign = $__coaxRoot.FindAll({
                    param($__coaxN)
                    $__coaxN -is [System.Management.Automation.Language.AssignmentStatementAst]
                }, $true)
                foreach ($__coaxA in $__coaxAssign) {
                    $__coaxL = $__coaxA.Left
                    if ($__coaxL -is [System.Management.Automation.Language.VariableExpressionAst] -and
                        $global:__coaxRoVars -contains $__coaxL.VariablePath.UserPath) {
                        throw "COAX 终端拦截：不能给 PowerShell 只读自动变量 `$$($__coaxL.VariablePath.UserPath) 赋值（赋值会失败，变量仍指向原值）。命令未执行。"
                    }
                }
                if ($__coaxName -in @('Set-Variable', 'sv')) {
                    for ($__coaxI = 0; $__coaxI -lt $__coaxAst.CommandElements.Count - 1; $__coaxI++) {
                        $__coaxE = $__coaxAst.CommandElements[$__coaxI]
                        if ($__coaxE -is [System.Management.Automation.Language.CommandParameterAst] -and
                            $__coaxE.ParameterName -like 'Name*') {
                            $__coaxV = $__coaxAst.CommandElements[$__coaxI + 1]
                            if ($__coaxV -is [System.Management.Automation.Language.StringConstantExpressionAst] -and
                                $global:__coaxRoVars -contains $__coaxV.Value) {
                                throw "COAX 终端拦截：不能给 PowerShell 只读自动变量 `$$($__coaxV.Value) 赋值（赋值会失败，变量仍指向原值）。命令未执行。"
                            }
                        }
                    }
                }
                if ($global:__coaxDeleteNames -notcontains $__coaxName) { return }
                foreach ($__coaxE in $__coaxAst.CommandElements) {
                    $__coaxHit = $null
                    if ($__coaxE -is [System.Management.Automation.Language.VariableExpressionAst]) {
                        $__coaxHit = $__coaxE.VariablePath.UserPath
                        if ($__coaxE.VariablePath.DriveName -eq 'env' -and
                            $__coaxE.VariablePath.UnqualifiedPath -eq 'USERPROFILE') { $__coaxHit = 'env:USERPROFILE' }
                    }
                    elseif ($__coaxE -is [System.Management.Automation.Language.ExpandableStringExpressionAst]) {
                        $__coaxS = $__coaxE.Value.Trim()
                        if ($__coaxS -match '^\$HOME[\\/]?$' -or $__coaxS -match '^\$\{HOME\}[\\/]?$' -or
                            $__coaxS -match '^\$env:USERPROFILE[\\/]?$' -or
                            $__coaxS -match '^\$\{env:USERPROFILE\}[\\/]?$') {
                            $__coaxHit = $__coaxS
                        }
                    }
                    elseif ($__coaxE -is [System.Management.Automation.Language.StringConstantExpressionAst]) {
                        $__coaxS = $__coaxE.Value.Trim()
                        if ($__coaxS -eq '~' -or $__coaxS -eq '%USERPROFILE%' -or
                            $__coaxS -match '^[A-Za-z]:[\\/]$' -or $__coaxS -match '^[A-Za-z]:[\\/]Users$') {
                            $__coaxHit = $__coaxS
                        }
                    }
                    if (-not $__coaxHit) { continue }
                    $__coaxProtected = ($global:__coaxRoVars -contains $__coaxHit) -or
                        ($__coaxHit -in @('env:USERPROFILE', '~', '%USERPROFILE%')) -or
                        ($__coaxHit -match '^[A-Za-z]:[\\/](Users)?$')
                    if ($__coaxProtected) {
                        throw "COAX 终端拦截：删除操作数 '$__coaxHit' 是受保护位置或 PowerShell 只读自动变量。命令未执行。"
                    }
                }
            }
            Set-PSReadLineKeyHandler -Chord Enter -Function ValidateAndAcceptLine
        } catch { }
        """;

    /// <summary>生成注入到 PowerShell 终端的初始化脚本（与 shell 集成脚本拼接后走 -EncodedCommand）。</summary>
    public static string Build() => Template
        .Replace("__COAX_VARS__", Join(DestructiveCommandPolicy.ReadOnlyAutomaticVariables))
        .Replace("__COAX_DELETE__", Join(DestructiveCommandPolicy.DeleteCommandNames));

    private static string Join(IReadOnlyList<string> names) =>
        string.Join(",", names.Select(name => "'" + name.Replace("'", "''") + "'"));
}
