using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Coax.Desktop;
using Xunit;

namespace Coax.Desktop.Tests;

/// <summary>U-01：Program.cs 声明式参数表解析与 <c>--</c> 分隔位置参数。</summary>
[Collection("ProgramStatic")]
public sealed class B4aProgramArgsTests
{
    private static string TempFile(string name)
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-args-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, name);
        File.WriteAllText(file, "x");
        return file;
    }

    [Fact]
    public void Leader_Pipe_Value_Is_Not_Treated_As_Startup_File()
    {
        var file = TempFile("file.txt");
        try
        {
            Program.ResetArgsForTest();
            Program.ParseArgs(["--leader-pipe", "x", file]);
            Assert.Equal("x", Program.LeaderPipe);
            Assert.True(Program.UseLeader);
            Assert.Equal(Path.GetFullPath(file), Program.StartupFile);
        }
        finally
        {
            Program.ResetArgsForTest();
            try { Directory.Delete(Path.GetDirectoryName(file)!, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void Leader_Socket_Value_Is_Not_Treated_As_Startup_File()
    {
        var file = TempFile("file.txt");
        try
        {
            Program.ResetArgsForTest();
            Program.ParseArgs(["--leader-socket", "sock.sock", file]);
            Assert.Equal("sock.sock", Program.LeaderSocket);
            Assert.True(Program.UseLeader);
            Assert.Equal(Path.GetFullPath(file), Program.StartupFile);
        }
        finally
        {
            Program.ResetArgsForTest();
            try { Directory.Delete(Path.GetDirectoryName(file)!, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void Double_Dash_Allows_Leading_Dash_Positional_When_File_Exists()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-args-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = Directory.GetCurrentDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "--weird.txt"), "x");
            Directory.SetCurrentDirectory(dir);
            Program.ResetArgsForTest();
            Program.ParseArgs(["--", "--weird.txt"]);
            Assert.Equal(Path.GetFullPath("--weird.txt"), Program.StartupFile);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
            Program.ResetArgsForTest();
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void Double_Dash_With_Missing_File_Does_Not_Throw_Or_Set_File()
    {
        Program.ResetArgsForTest();
        try
        {
            Program.ParseArgs(["--", "--no-such-file-" + Guid.NewGuid().ToString("N") + ".txt"]);
            Assert.Null(Program.StartupFile);
        }
        finally { Program.ResetArgsForTest(); }
    }

    [Fact]
    public void Unknown_Dash_Flag_Is_Not_A_Positional_File()
    {
        var dir = Path.Combine(Path.GetTempPath(), "coax-args-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var previous = Directory.GetCurrentDirectory();
        try
        {
            File.WriteAllText(Path.Combine(dir, "--unknown.txt"), "x");
            Directory.SetCurrentDirectory(dir);
            Program.ResetArgsForTest();
            Program.ParseArgs(["--unknown.txt"]);
            Assert.Null(Program.StartupFile);
        }
        finally
        {
            Directory.SetCurrentDirectory(previous);
            Program.ResetArgsForTest();
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void Ab_Runtime_Splits_Name_And_Seconds()
    {
        Program.ResetArgsForTest();
        try
        {
            Program.ParseArgs(["--ab-runtime", "blur:12"]);
            Assert.Equal("blur:12", Program.AbRuntime);
            Assert.Equal("blur", Program.AbRuntimeTarget);
            Assert.Equal(12, Program.AbRuntimeAtSec);

            Program.ResetArgsForTest();
            Program.ParseArgs(["--ab-runtime", "blur"]);
            Assert.Equal("blur", Program.AbRuntime);
            Assert.Equal("", Program.AbRuntimeTarget);
            Assert.Equal(0, Program.AbRuntimeAtSec);
        }
        finally { Program.ResetArgsForTest(); }
    }

    [Fact]
    public void Boolean_And_Value_Flags_Mix_With_Invalid_Number_Fallbacks()
    {
        Program.ResetArgsForTest();
        try
        {
            Program.ParseArgs([
                "--mock", "--cwd", "dir", "--shot-exit", "--shot-wait", "abc",
                "--exit-after", "bad", "--leader", "--no-leader",
            ]);
            Assert.True(Program.UseMockAgent);
            Assert.Equal("dir", Program.StartupCwd);
            Assert.True(Program.ShotExit);
            Assert.Equal(3, Program.ShotWaitSeconds);
            Assert.Equal(0, Program.ExitAfterSeconds);
            Assert.False(Program.UseLeader);
        }
        finally { Program.ResetArgsForTest(); }
    }

    [Fact]
    public void Value_Flag_At_End_Without_Value_Is_Ignored()
    {
        Program.ResetArgsForTest();
        try
        {
            Program.ParseArgs(["--leader-pipe"]);
            Assert.Null(Program.LeaderPipe);
            Assert.Null(Program.StartupFile);
        }
        finally { Program.ResetArgsForTest(); }
    }

    [Fact]
    public void Production_Shot_Arguments_Are_Flagged_For_Fast_Fail()
    {
        Program.ResetArgsForTest();
        try
        {
            Assert.False(Program.ShotRequiresProbe);
            Program.ParseArgs(["--shot", "dir"]);
            Assert.True(Program.ShotRequiresProbe);

            Program.ResetArgsForTest();
            Program.ParseArgs(["--shot-exit"]);
            Assert.True(Program.ShotRequiresProbe);

            Program.ResetArgsForTest();
            Program.ParseArgs(["--cwd", "dir"]);
            Assert.False(Program.ShotRequiresProbe);
        }
        finally { Program.ResetArgsForTest(); }
    }

    [Fact]
    public void ScheduleExit_With_Parsed_ExitAfter_Starts_And_Reset_Clears_Timer()
    {
        Program.ResetArgsForTest();
        Program.ResetExitTimerForTest();
        try
        {
            Program.ParseArgs(["--exit-after", "10"]);
            Program.ScheduleExit();
            Assert.True(Program.ExitTimerPendingForTest);
        }
        finally
        {
            Program.ResetExitTimerForTest();
            Program.ResetArgsForTest();
        }
    }

    [Fact]
    public async Task Exit_After_Timer_Is_Idempotent_And_Clears_Field_After_Firing()
    {
        Program.ResetExitTimerForTest();
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        try
        {
            Program.ScheduleExitCore(TimeSpan.FromMilliseconds(120), () =>
            {
                Interlocked.Increment(ref count);
                fired.TrySetResult();
            });
            Program.ScheduleExitCore(TimeSpan.FromMilliseconds(120), () => Interlocked.Increment(ref count));
            Assert.True(Program.ExitTimerPendingForTest);
            await fired.Task.WaitAsync(TimeSpan.FromSeconds(5));
            for (var i = 0; i < 50 && Program.ExitTimerPendingForTest; i++)
                await Task.Delay(10);
            Assert.False(Program.ExitTimerPendingForTest);
            await Task.Delay(200);
            Assert.Equal(1, count);
        }
        finally { Program.ResetExitTimerForTest(); }
    }

    [Fact]
    public void ScheduleExit_With_Zero_Seconds_Does_Not_Start_Timer()
    {
        Program.ResetArgsForTest();
        Program.ResetExitTimerForTest();
        try
        {
            Program.ScheduleExit();
            Assert.False(Program.ExitTimerPendingForTest);
        }
        finally { Program.ResetExitTimerForTest(); }
    }
}
