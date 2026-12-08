using LiteLogin.Forms;
using LiteLogin.Services;
using LiteLogin.Testing;

namespace LiteLogin;

internal static class Program
{
    private const string MutexName = @"Local\LiteLogin_SingleInstance_v1";
    private const string ActivateEventName = @"Local\LiteLogin_ActivateWindow_v1";

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();

        if (args.Any(a => a.Equals("--self-test", StringComparison.OrdinalIgnoreCase)))
        {
            return SelfTestRunner.RunAllAsync().GetAwaiter().GetResult();
        }

        // 1. Verify signed litelogin.guard & exact SHA-256 hash of LiteLogin.exe on disk
        if (!SecurityGuardPolicyService.VerifyBinaryAndGuardIntegrity(allowMissingInDevTest: false, out var guardErr))
        {
            LicenseGuardService.RevokeLocalAuthorization();
            MessageBox.Show(
                guardErr,
                "Cảnh báo Toàn vẹn Bảo mật — LiteLogin",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return 0;
        }

        // 2. Verify no debugger / memory tampering
        if (!LicenseGuardService.EnforceRuntimeIntegrity())
        {
            return 0;
        }

        using var instanceMutex = new Mutex(initiallyOwned: true, MutexName, out bool createdNew);
        if (!createdNew)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ActivateEventName);
                evt.Set();
            }
            catch { }
            return 0;
        }

        using var activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            MessageBox.Show(
                $"Đã xảy ra lỗi:\n{e.Exception.Message}",
                "LiteLogin",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        };

        _ = LicenseGuardService.SyncNetworkClockAsync();

        if (!LicenseGuardService.TryLoadSavedLicense(out _, out var authReason))
        {
            using var actForm = new ActivationForm(authReason == "Chưa kích hoạt bản quyền." ? null : authReason);
            if (actForm.ShowDialog() != DialogResult.OK)
            {
                return 0;
            }
        }

        // 3. Check live online Server / Blocklist revocation before opening workspace
        var (remoteAllowed, remoteReason) = Task.Run(SecurityGuardPolicyService.CheckRemoteAuthorizationAsync).GetAwaiter().GetResult();
        if (!remoteAllowed)
        {
            LicenseGuardService.RevokeLocalAuthorization();
            MessageBox.Show(
                $"🚫 Quyền truy cập đã bị từ chối:\n\n{remoteReason}",
                "LiteLogin Bảo mật Bản quyền",
                MessageBoxButtons.OK,
                MessageBoxIcon.Stop);
            return 0;
        }

        try
        {
            LicenseGuardService.EnsureAuthorizedForOperation();
        }
        catch
        {
            return 0;
        }

        var storage = new StorageService();
        using var runner = new BrowserRunnerService(storage);
        var mainForm = new MainForm(storage, runner);

        var ipcCts = new CancellationTokenSource();
        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { activateEvent, ipcCts.Token.WaitHandle };
            while (!ipcCts.IsCancellationRequested)
            {
                int signaled = WaitHandle.WaitAny(handles);
                if (signaled == 0 && !mainForm.IsDisposed && mainForm.IsHandleCreated)
                {
                    mainForm.BeginInvoke(mainForm.RestoreFromTrayOrActivate);
                }
                else
                {
                    break;
                }
            }
        });

        Application.Run(mainForm);
        ipcCts.Cancel();
        return 0;
    }
}
