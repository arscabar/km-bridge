// Virtual desktops and remote clipboard owners may block while rendering data.
// Keep all clipboard retries and file inspection off the input message loop.
internal sealed class ClipboardThread : IDisposable
{
    private readonly ClipboardSyncWindow window;

    public ClipboardThread(Func<bool> enabled, Action<string> text, Action<FileTransferItem[]> files)
    {
        var ready = new TaskCompletionSource<ClipboardSyncWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                using var form = new ClipboardSyncWindow(enabled, text, files);
                ready.SetResult(form);
                Application.Run();
            }
            catch (Exception ex)
            {
                if (!ready.TrySetException(ex)) EventLog.Add("[CLIP] 클립보드 동기화 중단");
            }
        }) { IsBackground = true, Name = "KM Bridge clipboard" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        window = ready.Task.GetAwaiter().GetResult();
    }

    public void ApplyRemoteText(string text) => window.ApplyRemoteText(text);
    public void ApplyRemoteFiles(string[] paths) => window.ApplyRemoteFiles(paths);

    public void Dispose()
    {
        if (window.IsHandleCreated) window.BeginInvoke(Application.ExitThread);
    }
}
