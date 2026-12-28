#if COAX_PROBE
using Avalonia.Threading;
using Coax.Desktop.ViewModels;

namespace Coax.Desktop.Views;

/// <summary>
/// grok 原生 <c>ask_user_question</c> 取证（<c>COAX_PROBE_ASK_USER=1</c> + mock 的
/// <c>GROK_MOCK_ASK_USER=1</c>）：mock 依次投递网关包裹 <c>_x.ai/ask_user_question</c> 与平铺
/// <c>x.ai/ask_user_question</c>；两张提问卡都要渲染、作答，回包写进 mock 正文
/// （<c>ask_wrapped=accepted/UI</c> / <c>ask_flat=accepted/Core</c>），且不出现 missing field outcome。
/// </summary>
public partial class MainWindow
{
    private async Task RunAskUserProbeAsync(string dir)
    {
        var lines = new List<string>();
        void Assert(string stage, bool ok, string detail) => lines.Add($"{stage} ok={ok} {detail}");

        for (var i = 0; i < 120 && _vm is null; i++) await Task.Delay(100);
        var vm = _vm;
        if (vm is null)
        {
            Assert("askUser.vm", false, "vm=<null>");
            WriteProbe(dir, "80-ask-user.probe.txt", lines);
            return;
        }

        var answered = new List<string>();
        try
        {
            async Task<ElicitationCardRow?> WaitCardAsync(int expected)
            {
                ElicitationCardRow? found = null;
                await WaitUntilAsync(() =>
                {
                    var cards = vm.DisplayRows.OfType<ElicitationCardRow>().ToList();
                    found = cards.LastOrDefault(c => !c.IsResolved);
                    return found is not null && cards.Count >= expected;
                }, 20000);
                return found;
            }

            // 1) 网关包裹形态。
            var wrapped = await WaitCardAsync(1);
            Assert("askUser.wrapped.card", wrapped is not null,
                wrapped is null
                    ? "card=<null>"
                    : $"message='{wrapped.Message}' fields={wrapped.Fields.Count} title='{wrapped.HeaderTitle}'");
            if (wrapped is null)
            {
                WriteProbe(dir, "80-ask-user.probe.txt", lines);
                return;
            }
            await ShotAsync(dir, "80a-ask-wrapped");
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                var field = wrapped.Fields[0];
                field.ChooseCommand.Execute(field.Options.FirstOrDefault(o => o.Title == "UI"));
                wrapped.SubmitCommand.Execute(null);
            });
            await Task.Delay(200);
            Assert("askUser.wrapped.submitted", wrapped.IsResolved, $"resolved={wrapped.IsResolved}");

            // 2) 平铺形态：第二张卡。
            var flat = await WaitCardAsync(2);
            Assert("askUser.flat.card", flat is not null,
                flat is null ? "card=<null>" : $"message='{flat.Message}' fields={flat.Fields.Count}");
            if (flat is not null)
            {
                await ShotAsync(dir, "80b-ask-flat");
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    var field = flat.Fields[0];
                    field.ChooseCommand.Execute(field.Options.FirstOrDefault(o => o.Title == "Core"));
                    flat.SubmitCommand.Execute(null);
                });
                await Task.Delay(200);
                Assert("askUser.flat.submitted", flat.IsResolved, $"resolved={flat.IsResolved}");
            }

            // 3) mock 正文回显两种形态的回包；回合收尾后读。
            var text = "";
            for (var i = 0; i < 300; i++)
            {
                text = await Dispatcher.UIThread.InvokeAsync(() =>
                    vm.DisplayRows.OfType<AssistantRow>().LastOrDefault()?.Text ?? "");
                if (text.Contains("ask_wrapped=", StringComparison.Ordinal)
                    && text.Contains("ask_flat=", StringComparison.Ordinal)
                    && !await Dispatcher.UIThread.InvokeAsync(() => vm.IsBusy))
                {
                    break;
                }
                await Task.Delay(100);
            }
            Assert("askUser.wrapped.accepted",
                text.Contains("ask_wrapped=accepted/UI", StringComparison.Ordinal), $"body={Excerpt(text)}");
            Assert("askUser.flat.accepted",
                text.Contains("ask_flat=accepted/Core", StringComparison.Ordinal), $"body={Excerpt(text)}");
            Assert("askUser.noMissingOutcome",
                !text.Contains("missing field outcome", StringComparison.Ordinal), $"body={Excerpt(text)}");
            // 槽释放后会话行必须收回 Idle：OnTurnCompleted 持槽快照会把它写成 Running。
            var tabStatus = await Dispatcher.UIThread.InvokeAsync(() =>
                vm.SessionTabs.FirstOrDefault(r => r.LocalId == vm.ActiveSessionRuntime?.LocalId)?.Status ?? "");
            Assert("askUser.tab.idle", tabStatus == "Idle", $"status='{tabStatus}'");
            await ShotAsync(dir, "80c-ask-done");
        }
        catch (Exception ex)
        {
            lines.Add($"askUser.crash ok=False {ex.GetType().Name}: {ex.Message}");
            lines.Add(ex.StackTrace ?? "");
        }
        finally
        {
            WriteProbe(dir, "80-ask-user.probe.txt", lines);
        }
    }

    private static string Excerpt(string text) =>
        text.Length <= 400 ? text.ReplaceLineEndings(" ") : text[..400].ReplaceLineEndings(" ") + "…";
}
#endif
