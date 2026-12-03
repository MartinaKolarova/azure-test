using ProcessImage;

int passed=0;
async Task Test(string name, Func<Task> action)
{
    await action(); Console.WriteLine("PASS " + name); passed++;
}
void Check(bool value) { if (!value) throw new Exception("Synthetic assertion failed"); }
async Task Throws<T>(Func<Task> action) where T:Exception
{
    try { await action(); } catch(T) { return; }
    throw new Exception("Expected synthetic failure");
}
SourceVersion Source(string tag="a", Guid request=default) =>
    new("https://synthetic.invalid/imageanalysis/cv.pdf","cv.pdf",tag,null,request);

await Test("identity separates source, version and intentional replay", () =>
{
    var source=Source(); var key=ProcessingPolicy.Key(source);
    Check(key.Length==64 && key==ProcessingPolicy.Key(Source()));
    Check(key!=ProcessingPolicy.Key(Source("b")));
    Check(key!=ProcessingPolicy.Key(Source(request:Guid.NewGuid())));
    Check(key!=ProcessingPolicy.Key(source with {Source="https://other.invalid/imageanalysis/cv.pdf"}));
    Check(ProcessingPolicy.Key(source with {Source="ab",ETag="c"})!=
          ProcessingPolicy.Key(source with {Source="a",ETag="bc"}));
    return Task.CompletedTask;
});

await Test("repeat and delayed delivery skip OCR after complete insert", async () =>
{
    var s=new MemoryStore();var o=new FakeOcr();var e=new ProcessingEngine(s,o);
    Check(await e.Process(Source(),default));Check(!await e.Process(Source(),default));
    Check(s.Rows.Count==1 && o.Submissions==1 && s.Rows.Values.Single().Contacts.Status=="CONTACT_PARTIAL");
});

await Test("12 simultaneous deliveries insert once; OCR repetition is an explicit compromise", async () =>
{
    var s=new MemoryStore();var o=new FakeOcr{ExpectedEntrants=12,Gate=new(TaskCreationOptions.RunContinuationsAsynchronously)};
    var e=new ProcessingEngine(s,o);
    var runs=Enumerable.Range(0,12).Select(_=>e.Process(Source(),default)).ToArray();
    await o.AllEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
    o.Gate.SetResult();var results=await Task.WhenAll(runs);
    Check(results.Count(x=>x)==1 && s.Rows.Count==1 && o.Submissions==12);
});

await Test("failure before atomic insert leaves no row; retry can repeat OCR", async () =>
{
    var s=new MemoryStore{FailBeforeInsert=true};var o=new FakeOcr();var e=new ProcessingEngine(s,o);
    await Throws<IOException>(()=>e.Process(Source(),default));Check(s.Rows.Count==0);
    s.FailBeforeInsert=false;Check(await e.Process(Source(),default));
    Check(s.Rows.Count==1 && o.Submissions==2);
});

await Test("lost commit acknowledgement is recovered without another OCR", async () =>
{
    var s=new MemoryStore{FailAfterInsert=true};var o=new FakeOcr();var e=new ProcessingEngine(s,o);
    await Throws<IOException>(()=>e.Process(Source(),default));
    Check(!await e.Process(Source(),default));Check(s.Rows.Count==1 && o.Submissions==1);
});

await Test("download failure is recoverable and does not submit OCR", async () =>
{
    var s=new MemoryStore();var o=new FakeOcr{DownloadFails=true};var e=new ProcessingEngine(s,o);
    await Throws<IOException>(()=>e.Process(Source(),default));Check(o.Submissions==0 && s.Rows.Count==0);
    o.DownloadFails=false;Check(await e.Process(Source(),default));
});

await Test("ambiguous POST and poll failure leave no partial candidate", async () =>
{
    foreach(bool submit in new[]{true,false})
    {
        var s=new MemoryStore();var o=new FakeOcr{SubmitFails=submit,PollFails=!submit};
        var e=new ProcessingEngine(s,o);await Throws<TimeoutException>(()=>e.Process(Source(),default));
        Check(s.Rows.Count==0 && o.Submissions==1);
        o.SubmitFails=false;o.PollFails=false;Check(await e.Process(Source(),default));
        Check(s.Rows.Count==1 && o.Submissions==2);
    }
});

await Test("different content version and intentional replay produce distinct complete rows", async () =>
{
    var s=new MemoryStore();var e=new ProcessingEngine(s,new FakeOcr());
    Check(await e.Process(Source(),default));Check(await e.Process(Source("b"),default));
    Check(await e.Process(Source(request:Guid.NewGuid()),default));Check(s.Rows.Count==3);
});

await Test("late earlier attempt cannot overwrite a concurrent winner or manual classification", async () =>
{
    var s=new MemoryStore();var slow=new FakeOcr{Gate=new(TaskCreationOptions.RunContinuationsAsynchronously),Text="Old Person"};
    var older=new ProcessingEngine(s,slow).Process(Source(),default);
    await slow.AllEntered.Task;
    Check(await new ProcessingEngine(s,new FakeOcr{Text="New Person"}).Process(Source(),default));
    var key=ProcessingPolicy.Key(Source());
    s.Rows[key]=s.Rows[key] with {Contacts=new("Manual Person",null,null,"DUPLICATE")};
    slow.Gate.SetResult();Check(!await older);
    Check(s.Rows[key].Text=="New Person" && s.Rows[key].Contacts.Status=="DUPLICATE");
});

await Test("input type and byte limits reject before OCR; output limit before SQL", async () =>
{
    foreach(var bytes in new[]{Array.Empty<byte>(),new byte[ProcessingPolicy.MaxBytes+1],"not a PDF"u8.ToArray()})
    {
        var s=new MemoryStore();var o=new FakeOcr{Bytes=bytes};
        await Throws<InputRejected>(()=>new ProcessingEngine(s,o).Process(Source(),default));
        Check(o.Submissions==0 && s.Rows.Count==0);
    }
    var store=new MemoryStore();var service=new FakeOcr{Text=new string('x',ProcessingPolicy.MaxOcrChars+1)};
    await Throws<InputRejected>(()=>new ProcessingEngine(store,service).Process(Source(),default));
    Check(store.Rows.Count==0);
    var max=new byte[ProcessingPolicy.MaxBytes];"%PDF-"u8.CopyTo(max);
    ProcessingPolicy.ValidateFile("synthetic.pdf",max);
    await Throws<InputRejected>(()=>{ProcessingPolicy.ValidateFile("synthetic.exe",max);return Task.CompletedTask;});
});

await Test("invalid source metadata fails before any service call", async () =>
{
    var s=new MemoryStore();var o=new FakeOcr();
    foreach(var source in new[]{Source() with {ETag=""},Source() with {Name=new string('x',256)}})
        await Throws<InputRejected>(()=>new ProcessingEngine(s,o).Process(source,default));
    Check(s.Rows.Count==0 && o.Submissions==0);
});

await Test("CONTACT_DONE/PARTIAL and NO_OCR_TEXT keep their meanings", async () =>
{
    foreach(var (text,status) in new[]{
        ("Synthetic Person\nemail: synthetic@example.invalid\nphone: +420 123 456 789","CONTACT_DONE"),
        ("Synthetic Person\nemail: synthetic@example.invalid","CONTACT_PARTIAL"),("  ","NO_OCR_TEXT")})
    {
        var s=new MemoryStore();await new ProcessingEngine(s,new FakeOcr{Text=text}).Process(Source(),default);
        Check(s.Rows.Values.Single().Contacts.Status==status);
    }
    Check(ContactExtractor.Extract("Synthetic Person\n+420 123 456 789").Phone==null);
});

await Test("page and OCR assembly limits reject instead of silently truncating", async () =>
{
    Check(ProcessingPolicy.AssembleOcr(new[]{new[]{"Synthetic Person"}}).Contains("Synthetic Person"));
    await Throws<InputRejected>(()=>{ProcessingPolicy.AssembleOcr(new[]{new[]{"page 1"},new[]{"page 2"}});return Task.CompletedTask;});
    await Throws<InputRejected>(()=>{ProcessingPolicy.AssembleOcr(new[]{new[]{new string('x',ProcessingPolicy.MaxOcrChars)}});return Task.CompletedTask;});
});

await Test("production polling loop stops after 30 polls and spaces every call", async () =>
{
    int calls=0,delays=0;
    await Throws<TimeoutException>(()=>ProcessingPolicy.PollUntilComplete(
        _=>{calls++;return Task.FromResult<string?>(null);},
        (time,_)=>{Check(time==TimeSpan.FromSeconds(4));delays++;return Task.CompletedTask;},default));
    Check(calls==30 && delays==30);
    calls=0;
    Check(await ProcessingPolicy.PollUntilComplete(
        _=>Task.FromResult<string?>(++calls==2 ? "done" : null),(_,_)=>Task.CompletedTask,default)=="done");
    Check(calls==2);
});

await Test("poll errors are not internally retried", async () =>
{
    int calls=0;
    await Throws<IOException>(()=>ProcessingPolicy.PollUntilComplete(
        _=>{calls++;throw new IOException();},(_,_)=>Task.CompletedTask,default));
    Check(calls==1);
});

await Test("cancellation before commit leaves no partially populated row", async () =>
{
    using var cts=new CancellationTokenSource();
    var s=new MemoryStore();var o=new FakeOcr{BeforePollReturn=()=>cts.Cancel()};
    await Throws<OperationCanceledException>(()=>new ProcessingEngine(s,o).Process(Source(),cts.Token));
    Check(s.Rows.Count==0);
    int polls=0;
    await Throws<OperationCanceledException>(()=>ProcessingPolicy.PollUntilComplete(
        _=>{polls++;return Task.FromResult<string?>(null);},(_,_)=>Task.CompletedTask,cts.Token));
    Check(polls==0);
});

Console.WriteLine($"{passed} synthetic processing checks passed. No Azure, SQL server, credentials or real records used.");

// Exercises the real engine with an atomic in-memory store. Not proof of SQL DDL/locking.
sealed class MemoryStore:ICandidateStore
{
    public sealed record Row(string Text,Contacts Contacts);
    readonly object gate=new();
    public readonly Dictionary<string,Row> Rows=new();
    public bool FailBeforeInsert,FailAfterInsert;
    public Task<bool> Exists(string key,CancellationToken ct)
    {lock(gate)return Task.FromResult(Rows.ContainsKey(key));}
    public Task<bool> Insert(SourceVersion source,string text,Contacts contacts,CancellationToken ct)
    {
        lock(gate)
        {
            ct.ThrowIfCancellationRequested();
            if(FailBeforeInsert)throw new IOException();
            if(!Rows.TryAdd(ProcessingPolicy.Key(source),new(text,contacts)))return Task.FromResult(false);
            if(FailAfterInsert)throw new IOException();
            return Task.FromResult(true);
        }
    }
}
sealed class FakeOcr:IOcrService
{
    public byte[] Bytes="%PDF-synthetic"u8.ToArray();
    public string Text="Synthetic Person\nemail: synthetic@example.invalid";
    public int Submissions,ExpectedEntrants=1;public bool DownloadFails,SubmitFails,PollFails;
    public Action? BeforePollReturn;
    public TaskCompletionSource? Gate;
    public TaskCompletionSource AllEntered=new(TaskCreationOptions.RunContinuationsAsynchronously);
    public Task<byte[]> Download(SourceVersion source,CancellationToken ct)
    {if(DownloadFails)throw new IOException();return Task.FromResult(Bytes);}
    public async Task<Guid> Submit(byte[] bytes,CancellationToken ct)
    {
        if(Interlocked.Increment(ref Submissions)>=ExpectedEntrants)AllEntered.TrySetResult();
        if(Gate!=null)await Gate.Task.WaitAsync(ct);
        if(SubmitFails)throw new TimeoutException();
        return Guid.NewGuid();
    }
    public Task<string> Poll(Guid operation,CancellationToken ct)
    {if(PollFails)throw new TimeoutException();BeforePollReturn?.Invoke();return Task.FromResult(Text);}
}
