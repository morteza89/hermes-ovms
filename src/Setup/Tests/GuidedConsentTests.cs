using HermesOvms.Configuration;
using HermesOvms.Setup;
using Xunit;

namespace HermesOvms.Setup.Tests;

public sealed class GuidedConsentTests
{
    [Fact]
    public async Task CancelledRun_DoesNotStartAnyAction()
    {
        var fixture=new Fixture(ConsentKind.StageInstall);
        var engine=new GuidedSetupEngine(new(fixture,fixture,fixture,fixture,fixture,fixture,fixture,fixture,new PreviewLayout("unused")));
        using var cancellation=new CancellationTokenSource();cancellation.Cancel();
        var report=await engine.RunAsync(new("unused",null),new Progress<StepResult>(),new Progress<string>(),cancellation.Token);
        Assert.False(report.Succeeded);
        Assert.Empty(fixture.Commands);
        Assert.Equal(0,fixture.Decisions);Assert.Equal(0,fixture.Acquisitions);Assert.Equal(0,fixture.Detections);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Form_UsesExplicitUiDecision_AndCancellationNeverApproves(bool answer)
    {
        Exception? failure=null;
        var thread=new Thread(() =>
        {
            try
            {
                var calls=0;var uiThread=Environment.CurrentManagedThreadId;
                using var cancellation=new CancellationTokenSource();
                using var form=new GuidedSetupForm(_=>null!, (title,message) =>
                {
                    Assert.Equal(uiThread,Environment.CurrentManagedThreadId);
                    Assert.Equal("review",title);Assert.Equal("requested changes",message);
                    calls++;return answer;
                });
                _=form.Handle;
                var result=Task.Run(()=>form.ConfirmAsync(ConsentKind.StageInstall,"review","requested changes",cancellation.Token));
                var deadline=DateTime.UtcNow.AddSeconds(5);
                while(!result.IsCompleted && DateTime.UtcNow<deadline){System.Windows.Forms.Application.DoEvents();Thread.Sleep(1);}
                Assert.True(result.IsCompleted);
                Assert.Equal(answer,result.GetAwaiter().GetResult());Assert.Equal(1,calls);
                cancellation.Cancel();
                Assert.False(form.ConfirmAsync(ConsentKind.LaunchReadiness,"review","requested changes",cancellation.Token).GetAwaiter().GetResult());
                Assert.Equal(1,calls);
            }
            catch(Exception error){failure=error;}
        });
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        if(failure!=null)throw failure;
    }

    [Theory]
    [InlineData((int)ConsentKind.HermesAppInstaller)]
    [InlineData((int)ConsentKind.StageInstall)]
    [InlineData((int)ConsentKind.StageRepair)]
    [InlineData((int)ConsentKind.LaunchReadiness)]
    public async Task DeclinedAction_DoesNotInstallRepairOrLaunch_AndCanRetry(int value)
    {
        var kind=(ConsentKind)value;
        var root=Directory.CreateTempSubdirectory("guided-consent-");
        try
        {
            var executable=Path.Combine(root.FullName,SetupConstants.BundledPreviewExecutableName);
            File.WriteAllText(executable,"fixture");
            foreach(var relative in SetupConstants.RequiredPreviewRelativePaths)
            {
                var path=Path.Combine(root.FullName,relative);Directory.CreateDirectory(Path.GetDirectoryName(path)!);File.WriteAllText(path,"fixture");
            }
            var layout=new PreviewLayout(root.FullName);
            if(kind is ConsentKind.StageRepair or ConsentKind.LaunchReadiness)File.WriteAllText(layout.Journal,"fixture");
            var fixture=new Fixture(kind);
            var engine=new GuidedSetupEngine(new(fixture,fixture,fixture,fixture,fixture,fixture,fixture,fixture,layout));
            for(var retry=0;retry<2;retry++)
            {
                fixture.Commands.Clear();
                var report=await engine.RunAsync(new(executable,null),new Progress<StepResult>(),new Progress<string>(),default);
                Assert.False(report.Succeeded);
                Assert.Contains(report.Steps,step=>step.Status==StepStatus.Declined);
                Assert.DoesNotContain(fixture.Commands,command=>command is "install" or "repair" or "run-llm" or "run-whisper");
                Assert.Equal(0,fixture.Acquisitions);
            }
            Assert.Equal(2,fixture.Decisions);
        }
        finally{root.Delete(true);}
    }

    private sealed class Fixture(ConsentKind decline) : IPreviewProcessRunner, IPinnedLockVerifier, IHermesDetector,
        IHermesAcquirer, IIsolatedHomeInspector, IStockProfileMonitor, IProcessObserver, IUserConsent
    {
        internal List<string> Commands {get;}=[];
        internal int Decisions,Acquisitions,Detections;
        private static IntegrationProfile Profile()
        {
            var directory=new DirectoryInfo(AppContext.BaseDirectory);
            while(directory!=null && !File.Exists(Path.Combine(directory.FullName,"config","integration-v1.json")))directory=directory.Parent;
            return IntegrationProfile.Load(Path.Combine(directory!.FullName,"config","integration-v1.json"));
        }
        public LockVerification Verify(string bundleDirectory)=>new(true,"fixture",[],Profile());
        public HermesDetection Detect(IntegrationProfile profile){Detections++;return decline==ConsentKind.HermesAppInstaller?HermesDetection.NotInstalled("fixture"):new(HermesState.Found,"fixture",[]);}
        public async Task<AcquireResult> AcquireAsync(Func<AcquirePrompt,Task<bool>> confirm,IProgress<string> log,CancellationToken token)
        {
            if(!await confirm(new("fixture","fixture","1","fixture",1,1,"fixture")))return new(AcquireStatus.Declined,"declined");
            Acquisitions++;return new(AcquireStatus.HandedOff,"fixture");
        }
        public Task<bool> ConfirmAsync(ConsentKind kind,string title,string message,CancellationToken token)
        {Assert.Equal(decline,kind);Decisions++;return Task.FromResult(false);}
        public Task<PreviewProcessResult> RunAsync(string executable,IReadOnlyList<string> arguments,IReadOnlyDictionary<string,string?> environment,IProgress<string> progress,CancellationToken token)
        {
            Commands.Add(arguments[0]);
            return Task.FromResult(new PreviewProcessResult(arguments[0]=="verify-installed" && decline==ConsentKind.StageRepair?1:0,false,false,
                arguments[0]=="plan"?["GPU policy: IntelGpuUnqualifiedPreview; fixture","INSTALL READY (fixture)"]:["VERIFIED fixture"],[]));
        }
        public IsolatedHomeReport Inspect(IntegrationProfile profile,string assets,string home)=>new(true,true,true,true,[],null);
        public IReadOnlyList<StockProfileSnapshot> Capture()=>[];
        public IReadOnlyList<StockProfileDrift> Compare(IReadOnlyList<StockProfileSnapshot> before)=>[];
        public void RequireIsolated(string home){}
        public ObservedProcess? Observe(int pid)=>throw new InvalidOperationException("No service should launch.");
    }
}
