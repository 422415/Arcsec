using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

internal sealed class LabStation : ApplicationContext
{
    [DllImport("arcsec_lab", CallingConvention=CallingConvention.Cdecl)]
    static extern int lab_host(byte[] key, byte[] setup, byte[] code, ushort port);
    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint flags);

    internal static byte[] MakeCode(X509Certificate2 certificate)
    {
        var code = new byte[48];
        RandomNumberGenerator.Fill(code.AsSpan(0,16));
        certificate.GetCertHash(HashAlgorithmName.SHA256).CopyTo(code,16);
        return code;
    }
    internal static IPEndPoint Reserve()
    {
        using var server = new TcpListener(IPAddress.Loopback,0);
        server.Start();
        return (IPEndPoint)server.LocalEndpoint;
    }

    internal readonly X509Certificate2 Certificate = Program.NightCertificate();
    internal readonly IPEndPoint Address = Reserve();
    internal readonly byte[] Code;
    readonly byte[] setup = RandomNumberGenerator.GetBytes(16);
    readonly DateTime expires = DateTime.Now.AddHours(1);
    readonly CancellationTokenSource cancel = new();
    internal CancellationToken Stop => cancel.Token;
    readonly FileStream owner;
    readonly string reportRoot;
    readonly NotifyIcon tray;
    readonly System.Windows.Forms.Timer timer = new() { Interval = 1000 };
    readonly Task<int> transport;
    readonly Task coordinator;
    volatile string? run;
    string? pair;
    bool shown;
    readonly ToolStripMenuItem copy = new("Copy setup code");
    readonly ToolStripMenuItem state = new("Connecting…") { Enabled=false };

    internal LabStation(bool check)
    {
        string root = check ? Path.Combine(AppContext.BaseDirectory,"smoke-data") :
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"Arcsec-Lab");
        reportRoot=check ? root : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Directory.SetCurrentDirectory(Directory.CreateDirectory(root).FullName);
        owner = File.Open("station.lock",FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        File.Delete("pair.txt");
        File.Delete("error.txt");
        File.Delete("station.id");
        if (!File.Exists("key.bin"))
            File.WriteAllBytes("key.bin",ProtectedData.Protect(RandomNumberGenerator.GetBytes(32),null,DataProtectionScope.CurrentUser));
        byte[] key = ProtectedData.Unprotect(File.ReadAllBytes("key.bin"),null,DataProtectionScope.CurrentUser);
        if (key.Length != 32) throw new InvalidDataException("Invalid lab identity");
        Code = MakeCode(Certificate);
        var menu = new ContextMenuStrip();
        menu.Items.Add(state);
        menu.Items.Add(copy);
        copy.Enabled=false;
        copy.Click += (_,_) => { if (pair!=null && !File.Exists("phone.id") && DateTime.Now<expires) Clipboard.SetText(pair); };
        menu.Items.Add("Show lab status",null,(_,_)=>ShowStatus());
        menu.Items.Add("Forget phone and quit",null,(_,_)=>{
            if (MessageBox.Show("End testing and remove the paired phone?","Arcsec Lab",MessageBoxButtons.YesNo)==DialogResult.Yes) {
                File.Delete("phone.id");
                ExitThread();
            }
        });
        menu.Items.Add("Quit Arcsec Lab",null,(_,_)=>ExitThread());
        tray=new NotifyIcon { Text="Arcsec Lab", Icon=SystemIcons.Application, Visible=true, ContextMenuStrip=menu };
        tray.DoubleClick+=(_,_)=>ShowStatus();
        transport=Task.Factory.StartNew(()=>lab_host(key,setup,Code,(ushort)Address.Port),TaskCreationOptions.LongRunning);
        coordinator=Task.Run(Serve);
        timer.Tick+=(_,_)=>RefreshStatus();
        timer.Start();
    }

    void ShowStatus()
    {
        MessageBox.Show(state.Text+"\n\nOnly synthetic motion is available. Results go to this PC.\n"+
            (copy.Enabled ? $"Use Copy setup code in the tray menu before {expires:t}. Paste it into Arcsec Lab on the phone." :
            "Use the tray menu to forget the phone or quit."),"Arcsec Lab");
    }

    void RefreshStatus()
    {
        if (transport.IsCompleted || coordinator.IsCompleted)
        {
            timer.Stop();
            File.WriteAllText("error.txt",transport.Exception?.GetBaseException().Message ??
                coordinator.Exception?.GetBaseException().Message ?? "Lab transport unavailable. Check Internet access and restart Arcsec Lab.");
            MessageBox.Show(File.ReadAllText("error.txt"),"Arcsec Lab");
            ExitThread();
            return;
        }
        if (!File.Exists("station.id")) return;
        bool paired = File.Exists("phone.id");
        if (!paired && pair==null && DateTime.Now<expires)
        {
            byte[] id=File.ReadAllBytes("station.id");
            if (id.Length!=32) return;
            pair="ARC1."+Convert.ToBase64String([..id,..setup]).Replace('+','-').Replace('/','_');
            File.WriteAllText("pair.txt",pair);
        }
        copy.Enabled=!paired && DateTime.Now<expires;
        if (!copy.Enabled && pair!=null) { File.Delete("pair.txt"); pair=null; }
        tray.Text=state.Text=run!=null?"Arcsec Lab running":paired?"Arcsec Lab ready for paired phone":
            copy.Enabled?"Arcsec Lab ready to pair":"Restart Arcsec Lab for a new code";
        // Only request system wakefulness during an actual phone test.
        if (run!=null) SetThreadExecutionState(1);
        if (!shown && copy.Enabled)
        {
            shown=true;
            if (Environment.GetCommandLineArgs().Length==1)
            {
                if (MessageBox.Show("Copy the one-time setup code for this PC?\n\nPaste it in Arcsec Overnight Lab on your phone. The phone can start motion tests while this tray app is running. It cannot see or control your desktop.\n\nRight-click the tray icon to copy again, forget a phone or quit.",
                        "Pair Arcsec Lab",MessageBoxButtons.YesNo)==DialogResult.Yes) copy.PerformClick();
            }
            else tray.ShowBalloonTip(8000,"Arcsec Lab","Use the tray menu to copy the setup code.",ToolTipIcon.Info);
        }
    }

    internal string Begin()
    {
        var dir=Path.Combine(reportRoot,
            "Arcsec-Night-"+Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(5)));
        Directory.CreateDirectory(Path.Combine(dir,"reports"));
        File.WriteAllText(Path.Combine(dir,"host.pid"),Environment.ProcessId.ToString());
        File.WriteAllText(Path.Combine(dir,"station.run"),DateTimeOffset.Now.ToString("O"));
        run=dir;
        return dir;
    }

    async Task Serve()
    {
        while (!Stop.IsCancellationRequested)
        {
            string end="Finished";
            try { await Program.Run(true,this); }
            catch (OperationCanceledException) { end=Stop.IsCancellationRequested?"Host closed":"Time limit or idle timeout"; }
            catch (Exception e) { end=e.GetType().Name; throw; }
            finally
            {
                if (run is string path) File.WriteAllText(Path.Combine(path,"end.txt"),$"{DateTimeOffset.Now:O} {end}");
                run=null;
            }
        }
    }

    protected override void ExitThreadCore()
    {
        timer.Stop();
        cancel.Cancel();
        tray.Visible=false;
        tray.Dispose();
        if (!coordinator.IsFaulted) coordinator.Wait(3000);
        File.Delete("pair.txt");
        owner.Dispose();
        base.ExitThreadCore();
    }
}
