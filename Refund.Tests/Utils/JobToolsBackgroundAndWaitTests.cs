using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Refund.Jobs;
using Refund.Utils;
using Xunit;

namespace Refund.Tests.Utils;

/// <summary>
/// Pool worker jobs run several processes on one allocation, and the scheduler takes the job's outcome from the script's
/// exit status. A job whose processes crashed must not end as completed, and one that fails early must not cut the
/// others short. Cluster templates run in whatever shell the site uses, so the lines must mean the same in each.
/// </summary>
public class JobToolsBackgroundAndWaitTests
{
    private static readonly string[] Shells = new[] { "/bin/bash", "/bin/sh", "/bin/zsh", "/bin/dash", "/bin/ksh" }.Where(File.Exists).ToArray();

    public static IEnumerable<object[]> Cases() =>
        Shells.SelectMany(shell => new[] { new object[] { shell, -1, 0 }, new object[] { shell, 0, 3 }, new object[] { shell, 1, 3 } });

    [Theory]
    [MemberData(nameof(Cases))]
    public void ScriptWaitsForEveryProcessAndFailsWhenOneDid(string shell, int failing, int expectedExitCode)
    {
        string root = Directory.CreateTempSubdirectory("relay-background-").FullName;
        try
        {
            // The failing process exits at once; the others finish a second later.
            var commands = Enumerable.Range(0, 2)
                .Select(i => i == failing ? "sh -c 'exit 3'" : $"sh -c 'sleep 1; echo {i} >> finished'").ToList();
            string script = $"cd '{root}'\n" + string.Join("\n", JobTools.ComposeBackgroundAndWait(commands));

            using var process = Process.Start(new ProcessStartInfo(shell) { ArgumentList = { "-c", script } })!;
            Assert.True(process.WaitForExit(30_000), "script did not finish");

            Assert.Equal(expectedExitCode, process.ExitCode);
            Assert.Equal(failing < 0 ? 2 : 1, File.ReadAllLines(Path.Combine(root, "finished")).Length);
        }
        finally { Directory.Delete(root, true); }
    }

    public static IEnumerable<object[]> RelaunchCases() =>
        Shells.SelectMany(shell => new[]
            {
                // Fails twice, then succeeds: relaunched until it does.
                new object[] { shell, 2, 1, 0, 3 },
                // Always fails: started once and relaunched up to the cap, then its status ends the script.
                new object[] { shell, 99, 1, 1, 3 },
                // A final status is never relaunched: a sick device, bad arguments, a worker not executable or not found.
                new object[] { shell, 99, 3, 3, 1 },
                new object[] { shell, 99, 2, 2, 1 },
                new object[] { shell, 99, 126, 126, 1 },
                new object[] { shell, 99, 127, 127, 1 },
            });

    /// <summary>
    /// A process of a pool job that exits with an error is started again, so its allocation keeps every process; each
    /// relaunch gets its own id, and a template's <c>set -e</c> does not stop the relaunching.
    /// </summary>
    [Theory]
    [MemberData(nameof(RelaunchCases))]
    public void AFailedProcessIsRelaunchedUpToTheCap(string shell, int failures, int failureCode, int expectedExitCode, int expectedLaunches)
    {
        string root = Directory.CreateTempSubdirectory("relay-relaunch-").FullName;
        try
        {
            // Each launch records its id; a launch fails while fewer than `failures` launches came before it. The other
            // process succeeds at once, and must not be relaunched.
            string flaky = $"sh -c 'echo \"$1\" >> launches; [ $(wc -l < launches) -gt {failures} ] || exit {failureCode}' x \"w{JobTools.RelaunchSuffix}\"";
            var commands = new[] { flaky, "sh -c 'echo ok >> steady'" };
            string script = $"set -e\ncd '{root}'\n" + string.Join("\n", JobTools.ComposeBackgroundAndWait(commands, relaunches: 2, finalExitCodes: WarpToolsJobGpu.FinalWorkerExitCodes, relaunchDelaySeconds: 0));

            using var process = Process.Start(new ProcessStartInfo(shell) { ArgumentList = { "-c", script } })!;
            Assert.True(process.WaitForExit(30_000), "script did not finish");

            Assert.Equal(expectedExitCode, process.ExitCode);
            Assert.Equal(new[] { "w", "w-r1", "w-r2" }.Take(expectedLaunches), File.ReadAllLines(Path.Combine(root, "launches")));
            Assert.Single(File.ReadAllLines(Path.Combine(root, "steady")));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void WithoutRelaunchesTheLinesAreUnchanged()
    {
        // Class3D and Refine3D pools never relaunch.
        Assert.Equal(new[] { "a &", "pid0=$!", "rc=0", "wait \"$pid0\" || rc=$?", "(exit $rc)" }, JobTools.ComposeBackgroundAndWait(new[] { "a" }));
    }
}
