# 参与贡献 COAX

感谢你愿意改进 COAX。提交 Issue 或 Pull Request 前，请花两分钟阅读以下约定。

## 报告问题与提出需求

- **Bug**：使用 [Bug Report 模板](.github/ISSUE_TEMPLATE/bug_report.yml)，写清复现步骤、期望结果、实际结果、Windows 版本、COAX 版本或提交号；界面问题请附截图或探针产物。
- **功能需求**：使用 [Feature Request 模板](.github/ISSUE_TEMPLATE/feature_request.yml)，说明使用场景、期望交互与替代方案。
- 安全问题请勿公开提交 Issue，直接联系维护者。

## 提交 Pull Request

1. 先开 Issue 对齐方案，较大改动先在 `docs/design/todo/` 写设计说明。
2. 从最新 `main` 拉分支；合并前先 rebase 到 `main`，**禁止 merge 提交**，主线必须保持线性历史。
3. 提交说明用中文，沿用 `feat:` / `fix:` / `docs:` / `refactor:` 前缀，并与现有风格一致。
4. 遵循 `agent.md` 中的通用规则：
   - 视觉与交互改动走主题令牌与既有控件基元，不写硬编码色值；
   - 项目不写单元测试，验收以真实宿主探针（截图 + 布局树 + 样式回读）、离线 Spike 场景与 CI `aot-gate` 为准；
   - 提交前扫描 diff 中的临时调试开关、噪声日志与写死参数。
5. 本地至少验证：
   ```powershell
   pwsh -File build.ps1 -Dev -Fast
   # 受影响场景（示例）
   pwsh -File scripts/agent/probe.ps1 shot master-worker -Full
   ```
6. 在 PR 描述中写清改动内容、原因、验证命令与结果、风险与未验证项；界面改动附改动前后截图。

## 文档与素材

- 设计决策与验收记录放在 `docs/design/`（`todo/`、`done/`、`deprecated/`），索引见 `docs/design/README.md`。
- README 截图放在 `docs/assets/screenshots/`，使用当前版本的真实界面截图。

## English summary

- Open an issue first for substantial changes; use the issue templates.
- Rebase your branch onto `main`; merge commits are not allowed.
- Write commit messages in Chinese (e.g. `fix: ...`), keep diffs free of debug leftovers.
- This project verifies behavior with real-host probes (`scripts/agent/probe.ps1`), offline `Coax.Spike` scenarios and the `aot-gate` CI workflow instead of unit tests. Attach evidence (screenshots, layout tree, probe JSON) to your PR.
- By contributing, you agree that your contributions are licensed under the MIT License.
