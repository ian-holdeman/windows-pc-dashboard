using System;
using System.Threading;
using System.Threading.Tasks;
using PcDashboard.Core;
using PcDashboard.Infrastructure;

namespace PcDashboard.App;

public sealed partial class MainWindow
{
    private sealed class VerificationInnoBackend(InstalledApp app) : IInnoUninstallBackend
    {
        public int ExecutionCalls;
        public bool CanPrepare(InstalledApp selected, out string reason) { reason = ""; return selected == app; }
        public Task<InnoUninstallSnapshot> PrepareAsync(InstalledApp selected, CancellationToken cancellationToken)
        {
            var now = DateTimeOffset.UtcNow;
            var registration = new InnoRegistration(app, "C:\\Demo Inno", "6.4.0", "C:\\Demo Inno", false);
            var executable = new InnoReviewedFile("C:\\Demo Inno\\unins000.exe", "demo:exe", 100, now, now, new string('A', 64));
            var data = new InnoReviewedFile("C:\\Demo Inno\\unins000.dat", "demo:dat", 100, now, now, new string('B', 64));
            return Task.FromResult(new InnoUninstallSnapshot(app, executable.Path, "C:\\Demo Inno", "x64", "user", executable.Sha256,
                "CN=Demo signer", "Demo signer", new string('C', 64), registration, executable, data, null, new("DemoInno", app.Name, 64, 0, true)));
        }
        public Task<bool> RevalidateAsync(InnoUninstallSnapshot snapshot, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<MsiUninstallResult> ExecuteAsync(InnoUninstallSnapshot snapshot)
        { ExecutionCalls++; throw new InvalidOperationException("UI verification must never launch an uninstaller."); }
    }
}
