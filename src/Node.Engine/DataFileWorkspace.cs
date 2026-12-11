using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Node.Contracts;
using Node.Engine.Verification;

namespace Node.Engine;

/// <summary>Generic TXT I/O lab. Lines are DATA, never proxy endpoints or account checks.</summary>
public sealed partial class DataFileWorkspace : IDisposable, IAsyncDisposable
{
    private const int LiveResultCapacity=100;
    public const int ChunkBytes = 4 * 1024 * 1024, MaximumLineBytes = 1024 * 1024;
    public const long MaximumFileBytes = 16L * 1024 * 1024 * 1024;
    public static readonly string[] Categories = ["Parsed", "Empty", "InvalidUtf8", "TooLong", "PasswordCorrect", "PasswordIncorrect", "NotActivated", "Locked", "TwoFactor", "NotExists", "Timeout", "Other", "Skipped"];
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly string dataRoot;
    private readonly string root;
    private readonly string tasksRoot;
    private readonly TaskHistoryStore history;
    /// <summary>历史库是否为临时库（不落盘到 data）。</summary>
    public bool EphemeralHistory { get; private init; }
    private readonly HashSet<string> historyImported=[];
    private readonly object sync = new();
    private readonly WorkspaceLockObservation workspaceLock=new();
    private Func<string,StallWorkSnapshot>? sidebandCapture;
    private readonly object maintenanceSync=new();
    private readonly Dictionary<string, Job> jobs = new();
    private Job? previewJob;
    private readonly SemaphoreSlim scanGate = new(1, 1);
    private readonly Dictionary<string, SemaphoreSlim> uploadLocks = new();
    private readonly CancellationTokenSource stopping = new();
    private readonly object disposalSync = new();
    private Task? disposal;
    private int shutdownStarted;
    public bool IsStopping => Volatile.Read(ref shutdownStarted)!=0;
    public bool IsBusy => scanGate.CurrentCount == 0 || exportGate.CurrentCount == 0;

    public DataFileWorkspace(string dataRoot,IDeviceRegistrar deviceRegistrar,IAccountVerifier accountVerifier,bool ephemeralHistory=false) { registrar=deviceRegistrar??throw new ArgumentNullException(nameof(deviceRegistrar));verifier=accountVerifier??throw new ArgumentNullException(nameof(accountVerifier));var data=Path.GetFullPath(dataRoot);this.dataRoot=data;root = Path.Combine(data, "file-cache");tasksRoot=Path.Combine(data,"tasks"); Directory.CreateDirectory(root);Directory.CreateDirectory(tasksRoot);history=new(ephemeralHistory?Path.Combine(Path.GetTempPath(),"datav-"+Guid.NewGuid().ToString("N")+".sqlite"):Path.Combine(data,"history.sqlite")); EphemeralHistory=ephemeralHistory; }
    public string HistoryDatabasePath=>history.Path;
    public bool ProxyFlowBusy { get { lock (sync) return jobs.Values.Any(j => (j.View.State == "Running"||j.Finalizing) && j.View.ProxyFlow); } }
    private string OwnerRoot(string owner) => Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(owner))));
    private string Folder(string owner, string id)
    {
        if (!Guid.TryParseExact(id, "N", out _)) throw new ArgumentException("Invalid input id.");
        var legacy=Path.Combine(OwnerRoot(owner), id);if(Directory.Exists(legacy))return legacy;
        var relative=history.ResultDirectory(owner,id);if(relative.Length==0)return legacy;
        var resolved=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(root)!,relative));
        if(!resolved.StartsWith(tasksRoot+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)||!Path.GetFileName(resolved).EndsWith("_"+id,StringComparison.Ordinal))throw new InvalidDataException("Invalid task directory.");return resolved;
    }
    private static void Store<T>(string path, T value)
    {
        AtomicJsonFile.Write(path,value,Json);
    }
    private static T Load<T>(string path) => AtomicJsonFile.Read<T>(path,Json);
    private static string SafeName(string name)
    {
        name = Path.GetFileName(name);
        if (name.Length is < 1 or > 200 || name.Any(char.IsControl) || !name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Only TXT files are supported.");
        return name;
    }
    public UploadFileView CreateUpload(string owner, UploadFileRequest request)
    {
        ObjectDisposedException.ThrowIf(IsStopping,this);
        var name = SafeName(request.Name);
        if (request.Size < 0 || request.Size > MaximumFileBytes || request.Fingerprint.Length > 512) throw new ArgumentException("Invalid upload size or fingerprint.");
        var id = Guid.NewGuid().ToString("N"); var folder = Folder(owner, id); Directory.CreateDirectory(folder);
        using (File.Create(Path.Combine(folder, "source.part"))) { }
        var view = new UploadFileView { Id = id, Name = name, Size = request.Size, Fingerprint = request.Fingerprint };
        Store(Path.Combine(folder, "upload.json"), view); return view;
    }
    public UploadFileView Upload(string owner, string id) => Load<UploadFileView>(Path.Combine(Folder(owner, id), "upload.json"));
    public async Task<UploadFileView> AppendChunkAsync(string owner, string id, long offset, Stream input, CancellationToken token)
    {
        var key = owner + ":" + id; SemaphoreSlim gate;
        lock (sync) { if (!uploadLocks.TryGetValue(key, out gate!)) uploadLocks[key] = gate = new(1, 1); }
        await gate.WaitAsync(token);
        var folder = Folder(owner, id); var temp = Path.Combine(folder, "chunk-" + Guid.NewGuid().ToString("N"));
        try
        {
            var view = Upload(owner, id);
            if (view.State != "Uploading" || offset != view.Received) throw new InvalidOperationException("Upload offset conflict; query received offset before resuming.");
            var available = new DriveInfo(Path.GetPathRoot(folder)!).AvailableFreeSpace;
            if (available < 1024L * 1024 * 1024 + ChunkBytes) throw new IOException("Disk low-water stop.");
            long count = 0; var buffer = new byte[65536];
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                int n;
                while ((n = await input.ReadAsync(buffer, token)) > 0)
                {
                    count += n;
                    if (count > ChunkBytes || offset + count > view.Size) throw new ArgumentException("Chunk exceeds size budget.");
                    await output.WriteAsync(buffer.AsMemory(0, n), token);
                }
            }
            if (count == 0 && view.Received < view.Size) throw new ArgumentException("Empty chunk.");
            var target = Path.Combine(folder, "source.part");
            using (var output = new FileStream(target, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                if (output.Length < view.Received) throw new InvalidDataException("Upload cache is truncated.");
                output.SetLength(view.Received); output.Position = view.Received;
                try { using var chunk = File.OpenRead(temp); chunk.CopyTo(output, 65536); output.Flush(true); }
                catch { output.SetLength(view.Received); throw; }
            }
            view = view with { Received = view.Received + count }; Store(Path.Combine(folder, "upload.json"), view); return view;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); gate.Release(); }
    }
    public DataFileView FinishUpload(string owner, string id, bool prepareOnly = false)
    {
        var folder = Folder(owner, id); var view = Upload(owner, id);
        if (view.Received != view.Size) throw new InvalidOperationException("Upload is incomplete.");
        if (File.Exists(Path.Combine(folder, "job.json"))) return Get(owner, id);
        var source = Path.Combine(folder, "source.txt");
        if (!File.Exists(source))
        {
            var normalized=UploadTextEncoding.NormalizeUpload(Path.Combine(folder,"source.part"),source,view.Size);
            view=view with{SourceEncoding=normalized.Label,EncodingConverted=normalized.Converted,NormalizedSize=normalized.OutputBytes};
            Store(Path.Combine(folder,"upload.json"),view);
        }
        var encoding=view.SourceEncoding.Length==0?"UTF-8":view.SourceEncoding;
        if(view.EncodingConverted)encoding+=" → UTF-8";
        var job = prepareOnly ? Prepare(owner, id, source, view.Name, "Upload",encoding) : Start(owner, id, source, view.Name, "Upload");
        Store(Path.Combine(folder, "upload.json"), view with { State = "Completed" }); return job;
    }
    public DataFileView StartLocal(string owner, string path, bool prepareOnly = false,Action<long,long,string,bool>? progress=null,CancellationToken cancellationToken=default)
    {
        ObjectDisposedException.ThrowIf(IsStopping,this);
        path = Path.GetFullPath(path); var info = new FileInfo(path); SafeName(info.Name);
        if (!info.Exists || info.Length > MaximumFileBytes) throw new ArgumentException("File missing or exceeds 16 GiB.");
        var id=Guid.NewGuid().ToString("N");var folder=Folder(owner,id);var cached=Path.Combine(folder,"source.txt");UploadTextEncodingResult? normalized=null;
        try
        {
            normalized=UploadTextEncoding.NormalizeLocalCopy(path,cached,info.Length,progress,cancellationToken);
            var encoding=normalized.Label+(normalized.Converted?" → UTF-8":"");var kind=normalized.Converted?"LocalConverted":"LocalOriginal";
            return prepareOnly?Prepare(owner,id,normalized.Path,info.Name,kind,encoding):Start(owner,id,normalized.Path,info.Name,kind);
        }
        catch
        {
            if(Directory.Exists(folder))Directory.Delete(folder,true);
            throw;
        }
    }
    public DataFileView PrepareAgain(string owner,string id)
    {
        var previous=Find(owner,id);string source,name,kind;
        lock(sync)
        {
            if(previous.View.State=="Running"||previous.Finalizing)throw new InvalidOperationException("当前任务仍在运行。");
            source=previous.SourcePath;name=previous.View.Name;kind=previous.View.Source;
        }
        VerifySource(previous);
        return Prepare(owner,Guid.NewGuid().ToString("N"),source,name,kind);
    }
    private DataFileView Start(string owner, string id, string source, string name, string kind)
    {
        if (!scanGate.Wait(0)) throw new InvalidOperationException("A file scan is already running.");
        try
        {
            var info = new FileInfo(source); var folder = Folder(owner, id); Directory.CreateDirectory(folder);
            var job = new Job { Owner = owner, Folder = folder, SourcePath = source, ModifiedTicks = info.LastWriteTimeUtc.Ticks,
                View = new() { Id = id, Name = name, Source = kind, State = "Running", TotalBytes = info.Length, RowsRead=0, Counts = Categories.ToDictionary(c => c, _ => 0L) }, Cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token) };
            lock (sync) jobs[owner + ":" + id] = job;
            Save(job);Store(Path.Combine(OwnerRoot(owner), "current.json"), id);
            job.Runner=Task.Run(() => Scan(job)); return Get(owner,id);
        }
        catch { scanGate.Release(); throw; }
    }
    private Task QueueSave(Job job,bool periodic=false)
    {
        lock(sync)
        {
            // Progress remains live in memory. Only periodic metadata/history
            // snapshots are throttled; start/control/terminal saves bypass this.
            if(periodic&&job.LastCheckpointTimestamp!=0&&Stopwatch.GetElapsedTime(job.LastCheckpointTimestamp)<TimeSpan.FromSeconds(30))return Task.CompletedTask;
            job.LastCheckpointTimestamp=Stopwatch.GetTimestamp();
            job.DurableCounts??=new(job.View.Counts);
            var snapshot=new Persisted{Options=job.RunOptions,Owner=job.Owner,View=job.View with{Counts=new(job.DurableCounts),ActiveStages=new(job.View.ActiveStages)},SourcePath=job.SourcePath,ModifiedTicks=job.ModifiedTicks,ProxyNodes=[..job.ProxyNodes]};
            void Failed(Exception error){lock(sync){job.PersistenceFailure=error;if(job.View.State=="Running")job.View=job.View with{Error="任务检查点保存失败："+error.GetType().Name};}}
            // Independent ordered writers: an old history transaction must not
            // prevent the latest terminal metadata file from being published.
            // Every save acknowledgement still requires BOTH destinations.
            job.MetadataCheckpoints??=new OrderedCheckpointWriter<Persisted>(saved=>
            {
                using(job.CheckpointObservation.Measure(1))Store(Path.Combine(job.Folder,"job.json"),saved);
            },Failed);
            job.Checkpoints??=new OrderedCheckpointWriter<Persisted>(saved=>
            {
                using(job.CheckpointObservation.Measure(2))history.Upsert(saved.Owner,saved.View,saved.SourcePath);
            },Failed);
            var version=++job.CheckpointVersion;
            return Task.WhenAll(job.MetadataCheckpoints.Submit(version,snapshot),job.Checkpoints.Submit(version,snapshot));
        }
    }
    private void Save(Job job)
    {
        if(Monitor.IsEntered(sync))throw new InvalidOperationException("Cannot wait for persistence under workspace lock.");
        QueueSave(job).GetAwaiter().GetResult();
    }
    private void SaveDeferred(Job job)
    {
        var saved=QueueSave(job);
        _=saved.ContinueWith(task=>{_=task.Exception;},CancellationToken.None,TaskContinuationOptions.OnlyOnFaulted|TaskContinuationOptions.ExecuteSynchronously,TaskScheduler.Default);
    }
    private static Task DrainCheckpoints(IEnumerable<Job> jobs)=>Task.WhenAll(jobs.SelectMany(j=>new[]{j.MetadataCheckpoints?.WhenIdle()??Task.CompletedTask,j.Checkpoints?.WhenIdle()??Task.CompletedTask}));
    private static bool IsTerminal(string state)=>state is "Completed" or "Cancelled" or "Failed" or "Interrupted";
    private static long CommittedLastLine(DataFileView view)=>checked(Math.Max(1,view.StartRow)-1+view.RowsCommitted);
    private static void ValidateCommittedPrefix(DataFileView view,string folder)
    {
        try
        {
            if(view.StartRow<0||view.RowsCommitted<0||view.Counts is null||view.Counts.Any(p=>p.Value<0||p.Value!=0&&!Categories.Contains(p.Key))||view.Counts.Values.Sum()!=view.RowsCommitted)
                throw new InvalidDataException("Committed result counts are invalid.");
            var last=CommittedLastLine(view);
            if(view.SqliteResultsVersion!=0)
            {
                if(view.SqliteResultsVersion!=1)throw new InvalidDataException("Unsupported SQLite result version.");
                // A primary-key count INSIDE this exact interval proves continuity.
                // Extra durable rows outside the published prefix are not adopted.
                if(view.RowsCommitted>0||File.Exists(Path.Combine(folder,"results.sqlite")))
                    SqliteResultStore.ValidatePrefix(folder,Math.Max(1,view.StartRow),last,view.Counts);
            }
            if (view.SqliteResultsVersion==0&&((view.VerificationEvidenceVersion>0&&(view.VerificationEvidenceVersion!=1||new FileInfo(Path.Combine(folder,"evidence.idx")).Length<checked(view.RowsCommitted*8))) ||
                (view.VerificationDurationVersion>0&&(view.VerificationDurationVersion!=1||new FileInfo(Path.Combine(folder,"verification-ms.idx")).Length<checked(view.RowsCommitted*4))) || view.RowsCommitted < 0 || view.Counts.Values.Sum() != view.RowsCommitted ||
                (view.SrpComputeDurationVersion>0&&(view.SrpComputeDurationVersion!=1||new FileInfo(Path.Combine(folder,"srp-compute-us.idx")).Length<checked(view.RowsCommitted*4))) ||
                (view.UseDevicePool&&(view.DeviceIndexVersion!=1||new FileInfo(Path.Combine(folder,"devices.idx")).Length<checked(view.RowsCommitted*12))) ||
                new FileInfo(Path.Combine(folder, "rows.bin")).Length < checked(view.RowsCommitted * 32) ||
                Categories.Any(c => view.Counts.GetValueOrDefault(c) > 0 && new FileInfo(Path.Combine(folder, c + ".idx")).Length < checked(view.Counts.GetValueOrDefault(c) * 8))))
                throw new InvalidDataException("Committed index prefix is incomplete; refusing corrupted recovery.");
        }
        catch(OverflowException error){throw new InvalidDataException("Committed result interval or counts overflow.",error);}
    }
    private static string TerminalCause(string? error)
    {
        error??="";
        // Only these generated recovery annotations are volatile; do not strip
        // arbitrary diagnostic text that may be the actual failure cause.
        foreach(var marker in new[]{"；已恢复历史终态，元数据修复失败：","；已恢复元数据终态，历史修复失败："})
        {var at=error.IndexOf(marker,StringComparison.Ordinal);if(at>=0)error=error[..at];}
        return error;
    }
    private Persisted ReconcileTerminal(string owner,Persisted saved,string folder)
    {
        if(!saved.View.ValidationStarted)return saved;
        var other=history.ReadView(owner,saved.View.Id);
        if(other is null)return saved;
        if(other.Id!=saved.View.Id||other.ResultDirectory!=saved.View.ResultDirectory)
            throw new InvalidDataException("任务终态记录冲突：历史与元数据身份或目录不一致。");
        var metadataTerminal=IsTerminal(saved.View.State);var historyTerminal=IsTerminal(other.State);
        if(metadataTerminal&&historyTerminal&&(saved.View.State!=other.State||saved.View.RowsCommitted!=other.RowsCommitted||
            saved.View.StartRow!=other.StartRow||saved.View.SqliteResultsVersion!=other.SqliteResultsVersion||saved.View.Counts is null||other.Counts is null||
            saved.View.Counts.Keys.Concat(other.Counts.Keys).Any(c=>saved.View.Counts.GetValueOrDefault(c)!=other.Counts.GetValueOrDefault(c))||TerminalCause(saved.View.Error)!=TerminalCause(other.Error)))
            throw new InvalidDataException($"任务终态记录冲突：元数据={saved.View.State}/{saved.View.RowsCommitted}，历史={other.State}/{other.RowsCommitted}；未覆盖任一原始记录。");
        if(saved.View.State=="Running"&&historyTerminal)
        {
            if(other.RowsCommitted<saved.View.RowsCommitted)throw new InvalidDataException("任务终态记录冲突：历史终态提交前缀落后。");
            ValidateCommittedPrefix(other,folder);
            saved=saved with{View=other with{Paused=false,Stopping=false,ActiveStages=new()}};
            try{Store(Path.Combine(folder,"job.json"),saved);}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException)
            {saved=saved with{View=saved.View with{Error=saved.View.Error+"；已恢复历史终态，元数据修复失败："+error.GetType().Name}};}
        }
        else if(metadataTerminal&&other.State=="Running")
        {
            if(saved.View.RowsCommitted<other.RowsCommitted)throw new InvalidDataException("任务终态记录冲突：元数据终态提交前缀落后。");
            ValidateCommittedPrefix(saved.View,folder);
            try{history.Upsert(owner,saved.View,saved.SourcePath);}
            catch(Exception error)when(error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
            {saved=saved with{View=saved.View with{Error=saved.View.Error+"；已恢复元数据终态，历史修复失败："+error.GetType().Name}};}
        }
        return saved;
    }
    private Job Find(string owner, string id)
    {
        lock(sync)if(jobs.TryGetValue(owner+":"+id,out var cached))return cached;
        lock(maintenanceSync)
        {
            lock(sync)if(jobs.TryGetValue(owner+":"+id,out var found))return found;
            var folder = Folder(owner, id); var saved = Load<Persisted>(Path.Combine(folder, "job.json"));
            saved=ReconcileTerminal(owner,saved,folder);
            var view = saved.View;
            ValidateCommittedPrefix(view,folder);
            if (view.State == "Running") view = view with { State = "Interrupted", Paused=false, Error = "进程中断；历史结果只读，请重新选择TXT并填写开始行号。" };
            var job = new Job { RunOptions=saved.Options,Owner = owner, Folder = folder, SourcePath = saved.SourcePath, ModifiedTicks = saved.ModifiedTicks, ProxyNodes = saved.ProxyNodes, View = view };
            lock(sync)jobs[owner + ":" + id] = job;StartPreload(job);return job;
        }
    }
    public DataFileView Get(string owner,string id)
    {
        var job=Find(owner,id);DataFileView view;bool finalizing;double speed;
        System.Collections.Concurrent.ConcurrentDictionary<string,int>? stages;
        using(workspaceLock.Observe(sync,"Get"))
        {
            view=job.View;finalizing=job.Finalizing;speed=job.FinalizingSpeed;stages=job.LiveStages;
        }
        // Published dictionaries are replaced, never mutated. Copy/sort outside
        // the workspace mutex; returned collections remain isolated from callers.
        return ProjectPublicView(view,finalizing,speed,stages);
    }
    private static DataFileView PublicView(Job job)=>ProjectPublicView(job.View,job.Finalizing,job.FinalizingSpeed,job.LiveStages);
    private static DataFileView ProjectPublicView(DataFileView view,bool finalizing,double speed,
        System.Collections.Concurrent.ConcurrentDictionary<string,int>? stages)=>view with
    {
        State=finalizing?"Running":view.State,
        Error=finalizing?"结果已返回，正在保存最终检查点…":view.Error,
        CurrentRowsPerSecond=finalizing?speed:view.CurrentRowsPerSecond,
        ActiveStages=stages is not null?stages.Where(item=>item.Value>0).OrderByDescending(item=>item.Value).ThenBy(item=>item.Key,StringComparer.Ordinal).ToDictionary(item=>item.Key,item=>item.Value,StringComparer.Ordinal):new(view.ActiveStages),
        Counts=new(view.Counts)
    };
    public DataFileView? Current(string owner)
    {
        var p = Path.Combine(OwnerRoot(owner), "current.json"); return File.Exists(p) ? Get(owner, Load<string>(p)) : null;
    }
    public DataFileView Cancel(string owner, string id)
    {
        var job=Find(owner,id);CancellationTokenSource? stop=null;
        lock(sync)
        {
            if(job.View.State!="Running"||job.StopRequested is null||job.StopRequested.IsCancellationRequested)return PublicView(job);
            var signal=job.PauseSignal;job.PauseSignal=null;signal?.TrySetResult();
            stop=job.StopRequested;
            job.View=job.View with{Paused=false,Stopping=true,CurrentRowsPerSecond=0,Error="停止中：不再领取新账号，等待已领取账号全部完成并入库。"};
        }
        stop.Cancel();SaveDeferred(job);
        return Get(owner,id);
    }
    public DataFileView Pause(string owner,string id,bool paused)
    {
        var job=Find(owner,id);lock(sync)
        {
            if(!job.View.ValidationStarted||job.View.State!="Running"||job.Cancellation is null||job.Cancellation.IsCancellationRequested)throw new InvalidOperationException("只有本次运行的任务可以暂停/继续；历史任务不可恢复。");
            if(paused)job.PauseSignal??=new(TaskCreationOptions.RunContinuationsAsynchronously);
            else{var signal=job.PauseSignal;job.PauseSignal=null;signal?.TrySetResult();}
            job.View=job.View with{Paused=paused,CurrentRowsPerSecond=paused?0:job.View.CurrentRowsPerSecond,Error=paused?"已暂停：不再领取新账号，已领取线程继续完成并入库。":""};
        }
        SaveDeferred(job);return Get(owner,id);
    }
    private async Task WaitForResumeAsync(Job job,CancellationToken token)
    {
        while(true){Task? wait;lock(sync)wait=job.PauseSignal?.Task;if(wait is null)return;await wait.WaitAsync(token);}
    }
    private static void VerifySource(Job job)
    {
        var info = new FileInfo(job.SourcePath);
        if (!info.Exists || info.Length != job.View.TotalBytes || info.LastWriteTimeUtc.Ticks != job.ModifiedTicks) throw new InvalidDataException("Source changed; re-register the file.");
    }
    private void Scan(Job job)
    {
        var clock = Stopwatch.StartNew(); long readTicks = 0, scanTicks = 0, commitTicks = 0, rows = 0, read = 0;
        var counts = new long[Categories.Length]; var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256); var strictUtf8 = new UTF8Encoding(false, true);
        var readBuffer = new byte[1024 * 1024]; var lineBuffer = new byte[MaximumLineBytes]; var record = new byte[32]; var index = new byte[8];
        long start = 0, length = 0, position = 0; var cr = false; var gateReleased = false; var lastCommit = 0L; long lastRows = 0; var peakManaged = GC.GetTotalMemory(false);
        FileStream? records = null; List<FileStream> categories = [];
        var token = job.Cancellation!.Token;
        void Finish(int delimiter)
        {
            var status = length > MaximumLineBytes ? 3 : length == 0 ? 1 : 0;
            if (status == 0)
            {
                try
                {
                    var skip = rows == 0 && length >= 3 && lineBuffer[0] == 239 && lineBuffer[1] == 187 && lineBuffer[2] == 191 ? 3 : 0;
                    if (length == skip) status = 1; else strictUtf8.GetCharCount(lineBuffer, skip, (int)length - skip);
                }
                catch (DecoderFallbackException) { status = 2; }
            }
            BinaryPrimitives.WriteInt64LittleEndian(record, start); BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(8), length); BinaryPrimitives.WriteInt64LittleEndian(record.AsSpan(16), length + delimiter); record[24] = (byte)status;
            records!.Write(record); BinaryPrimitives.WriteInt64LittleEndian(index, rows); categories[status].Write(index);
            counts[status]++; rows++; start = position; length = 0;
        }
        void Commit(string state, string error = "", string sha = "")
        {
            var before = Stopwatch.GetTimestamp(); records?.Flush(); foreach (var stream in categories) stream.Flush();
            commitTicks += Stopwatch.GetTimestamp() - before; peakManaged = Math.Max(peakManaged, GC.GetTotalMemory(false));
            lock (sync)
            {
                if(state!="Running"&&!job.Finalizing)job.FinalizingSpeed=job.View.CurrentRowsPerSecond;
                job.Finalizing=state!="Running";
                job.View = job.View with { State = state, Error = error, BytesRead = read, TotalRows = state == "Completed" ? rows : job.View.TotalRows, RowsCommitted = rows, RowsRead=rows,
                    Counts = Categories.Select((c, i) => (c, i)).ToDictionary(p => p.c, p => counts[p.i]), Sha256 = sha,
                    ElapsedMs = clock.ElapsedMilliseconds, ReadMs = readTicks * 1000d / Stopwatch.Frequency,
                    ScanMs = scanTicks * 1000d / Stopwatch.Frequency, CommitMs = commitTicks * 1000d / Stopwatch.Frequency,
                    MiBPerSecond = clock.Elapsed.TotalSeconds > 0 ? read / 1048576d / clock.Elapsed.TotalSeconds : 0,
                    RowsPerSecond = clock.Elapsed.TotalSeconds > 0 ? rows / clock.Elapsed.TotalSeconds : 0,
                    CurrentRowsPerSecond = clock.ElapsedMilliseconds > lastCommit ? (rows-lastRows)*1000d/(clock.ElapsedMilliseconds-lastCommit) : 0, PeakManagedBytes = peakManaged, WorkingSetBytes = Environment.WorkingSet, ResultIndexBytes = rows * 40 };
                job.DurableCounts=new(job.View.Counts);
            }
            if(state=="Running")QueueSave(job,periodic:true).GetAwaiter().GetResult();else Save(job);
            if(state!="Running"){lock(sync){scanGate.Release();gateReleased=true;job.Finalizing=false;}}
            lastRows = rows; lastCommit = clock.ElapsedMilliseconds;
            if (state == "Running" && new DriveInfo(Path.GetPathRoot(job.Folder)!).AvailableFreeSpace < 1024L * 1024 * 1024) throw new IOException("Result disk low-water stop.");
        }
        try
        {
            records = new FileStream(Path.Combine(job.Folder, "rows.bin"), FileMode.Create, FileAccess.Write, FileShare.Read, 1024 * 1024);
            foreach (var category in Categories) categories.Add(new FileStream(Path.Combine(job.Folder, category + ".idx"), FileMode.Create, FileAccess.Write, FileShare.Read, 65536));
            VerifySource(job);
            using var source = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, readBuffer.Length, FileOptions.SequentialScan);
            int n;
            while (true)
            {
                token.ThrowIfCancellationRequested(); var stamp = Stopwatch.GetTimestamp(); n = source.Read(readBuffer); readTicks += Stopwatch.GetTimestamp() - stamp;
                if (n == 0) break;
                if (read == 0 && n >= 2 && (readBuffer[0] == 255 && readBuffer[1] == 254 || readBuffer[0] == 254 && readBuffer[1] == 255 || n >= 4 && readBuffer[0] == 0 && readBuffer[1] == 0 && readBuffer[2] == 254 && readBuffer[3] == 255)) throw new InvalidDataException("Only UTF-8 TXT is supported.");
                hash.AppendData(readBuffer, 0, n); read += n; stamp = Stopwatch.GetTimestamp(); var offset = 0;
                while (offset < n)
                {
                    if (cr) { var lf = readBuffer[offset] == 10; if (lf) { offset++; position++; } Finish(lf ? 2 : 1); cr = false; if (offset == n) break; }
                    var remaining = readBuffer.AsSpan(offset, n - offset); var split = remaining.IndexOfAny((byte)13, (byte)10); var take = split < 0 ? remaining.Length : split;
                    var copy = (int)Math.Min(take, Math.Max(0, MaximumLineBytes - length)); if (copy > 0) remaining[..copy].CopyTo(lineBuffer.AsSpan((int)length));
                    length += take; position += take; offset += take;
                    if (offset < n) { var delimiter = readBuffer[offset++]; position++; if (delimiter == 13) cr = true; else Finish(1); }
                }
                scanTicks += Stopwatch.GetTimestamp() - stamp;
                if (clock.ElapsedMilliseconds - lastCommit >= 500) { token.ThrowIfCancellationRequested(); Commit("Running"); }
            }
            if (cr) Finish(1); else if (length > 0) Finish(0);
            VerifySource(job);
            records.Flush(true); foreach (var stream in categories) stream.Flush(true);
            Commit("Completed", sha: Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant());
        }
        catch (OperationCanceledException) { Commit("Cancelled", "已取消；已提交前缀仍可分页和导出。" ); }
        catch (Exception error) { Commit("Failed", "文件解析未完成：" + error.GetType().Name + "。请检查编码、源文件变化、磁盘空间和权限。" ); }
        finally { records?.Dispose(); foreach (var stream in categories) stream.Dispose(); hash.Dispose(); lock(sync){if(!gateReleased)scanGate.Release();job.Finalizing=false;} }
    }
    private static string Category(string category) => category == "all" || Categories.Contains(category) ? category : throw new ArgumentException("Unknown category.");
    // A business code and its server text ("em") are operator-facing facts, not secrets: they are
    // the only way to tell a rate limit from a device/IP rejection. Only credential material is
    // Business responses stay with the result; errors.txt is reserved for fatal program faults.
    internal static string DisplayReason(VerificationEvidence? evidence,byte fallbackReason,string sourceHint="")
    {
        var reason=SoftwareDiagnostics.Redact(evidence?.Reason??"",256).Trim();
        if(reason.Length==0)reason=MockDetail(fallbackReason);
        if(evidence?.SoftwareError is null||sourceHint.Length==0)return reason;
        return reason.Length==0?sourceHint:reason+"；"+sourceHint;
    }
    internal static VerificationEvidence? FilterTimeoutRawReason(VerificationEvidence? evidence,string status,bool debug)
    {
        // Normal-mode business timeouts keep counters/basic fields and summary,
        // not the original response. Fatal diagnostics remain independently logged.
        if(!debug&&status=="Timeout"&&evidence?.SoftwareError is {} error&&error.Category!="Fatal")
            return evidence with{SoftwareError=error with{RawError="",RawErrorTruncated=false}};
        return evidence;
    }
    internal static string AppleRawReason(VerificationEvidence? evidence,string status,bool debug=false)
    {
        if(!debug&&status=="Timeout")return "";
        if(evidence?.SoftwareError is not {Category:"Protocol"} error||
           status!="Other"&&!Node.Engine.Apple.AppleVerdict.IsRetryCode(error.ErrorType))return "";
        var raw=error.RawError.Length>0?error.RawError:error.Reason;
        return SoftwareDiagnostics.Redact(raw,2048).Trim();
    }
    private static string NormalizePreviewQuery(string? query)
    {
        query=(query??"").Trim();
        if(query.Length>254||query.Length>0&&!System.Text.RegularExpressions.Regex.IsMatch(query,@"^[^@\s]+@[^@\s]+$",System.Text.RegularExpressions.RegexOptions.CultureInvariant,TimeSpan.FromSeconds(1)))throw new ArgumentException("请输入完整邮箱（最长254字符），不支持模糊搜索。");
        return query;
    }
    public DataFilePage Preview(string owner,string id,string category,string query="")
    {
        Category(category);query=NormalizePreviewQuery(query);
        var watch=Stopwatch.StartNew();var job=Find(owner,id);var view=Get(owner,id);List<DataFileRow> rows;bool more;
        if(view.State=="Running")VerifySource(job);
        var live=view.State=="Running"?LivePage(owner,id,job,view,category,1,100,watch,query):null;
        if(live is not null&&query.Length==0)return live with{Preview=true,Query=query,HasMore=(category=="all"?view.RowsFinished:view.Counts.GetValueOrDefault(category))>live.Rows.Count};
        if(view.SqliteResultsVersion>0)
        {
            rows=view.RowsCommitted==0?[]:SqliteResultStore.Read(job.Folder,category,0,101,Math.Max(1,view.StartRow)-1,CommittedLastLine(view),query);
            if(live is not null)
                rows=rows.Concat(live.Rows).GroupBy(row=>row.LineNumber).Select(group=>group.First()).OrderBy(row=>row.LineNumber).Take(101).ToList();
            more=rows.Count>100||live?.HasMore==true;if(rows.Count>100)rows.RemoveAt(100);
            var proxies=history.ProxyAddresses(owner,id,rows.Select(row=>row.ProxyCatalogId).ToArray());var devices=history.DeviceDetails(owner,id,rows.Select(row=>row.DeviceCatalogId).ToArray());
            for(var i=0;i<rows.Count;i++){var row=rows[i];rows[i]=row with{ProxyAddress=proxies.GetValueOrDefault(row.ProxyCatalogId,row.ProxyAddress)};if(devices.TryGetValue(row.DeviceCatalogId,out var device))rows[i]=rows[i] with{DeviceId=device.Id,DeviceModel=device.Model,DeviceOsVersion=device.OsVersion};}
        }
        else
        {
            if(query.Length>0)throw new InvalidOperationException("旧二进制历史没有邮箱索引；不会执行海量模糊扫描，请导出后查询。");
            var legacy=Page(owner,id,category,1,100);rows=legacy.Rows.Take(100).ToList();more=legacy.Total>rows.Count;
        }
        return new(){Preview=true,LiveCache=live is not null,HasMore=more,Query=query,Total=rows.Count,Rows=rows,Page=1,PageSize=100,LiveCapacity=100,ReturnedTotal=live is not null?view.RowsFinished:view.RowsCommitted,QueryMs=watch.Elapsed.TotalMilliseconds};
    }
    public DataFilePage Page(string owner, string id, string category, long page, int size)
    {
        Category(category); if (page < 1 || size is < 1 or > 500) throw new ArgumentException("Invalid page.");
        var clock = Stopwatch.StartNew(); var job = Find(owner, id); var view = Get(owner, id);
        if(view.SqliteResultsVersion>0&&view.State!="Running")
        {
            var sqlTotal=category=="all"?view.RowsCommitted:view.Counts.GetValueOrDefault(category);var sqlSkip=checked((page-1)*size);
            var sqlRows=sqlSkip>=sqlTotal?[]:SqliteResultStore.Read(job.Folder,category,sqlSkip,(int)Math.Min(size,sqlTotal-sqlSkip),Math.Max(1,view.StartRow)-1,CommittedLastLine(view));
            var sqlProxy=history.ProxyAddresses(owner,id,sqlRows.Select(row=>row.ProxyCatalogId).ToArray());
            var sqlDevices=history.DeviceDetails(owner,id,sqlRows.Select(row=>row.DeviceCatalogId).ToArray());
            for(var i=0;i<sqlRows.Count;i++)
            {
                var row=sqlRows[i];sqlRows[i]=row with{ProxyAddress=sqlProxy.GetValueOrDefault(row.ProxyCatalogId,"")};
                if(sqlDevices.TryGetValue(row.DeviceCatalogId,out var device))sqlRows[i]=sqlRows[i] with{DeviceId=device.Id,DeviceModel=device.Model,DeviceOsVersion=device.OsVersion};
            }
            return new(){Total=sqlTotal,Page=page,PageSize=size,Rows=sqlRows,QueryMs=clock.Elapsed.TotalMilliseconds};
        }
        VerifySource(job);
        if(view.State=="Running")return LivePage(owner,id,job,view,category,page,size,clock);
        var total = category == "all" ? view.RowsCommitted : view.Counts.GetValueOrDefault(category); var skip = checked((page - 1) * size); var result = new List<DataFileRow>();
        if (skip >= total) return new() { Total = total, Page = page, PageSize = size, QueryMs = clock.Elapsed.TotalMilliseconds };
        using var records = new FileStream(Path.Combine(job.Folder, "rows.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var source = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var selected = category == "all" || total==0 ? null : new FileStream(Path.Combine(job.Folder, category + ".idx"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var durations=view.VerificationDurationVersion>0?new FileStream(Path.Combine(job.Folder,"verification-ms.idx"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite):null;
        using var srpCompute=view.SrpComputeDurationVersion>0?new FileStream(Path.Combine(job.Folder,"srp-compute-us.idx"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite):null;
        if (selected is not null) selected.Position = skip * 8;
        var record = new byte[32]; var index = new byte[8]; var preview = new byte[1024];var proxyIds=new List<int>();
        for (long i = skip; i < total && result.Count < size; i++)
        {
            long row = i; if (selected is not null) { selected.ReadExactly(index); row = BinaryPrimitives.ReadInt64LittleEndian(index); }
            if (records.Position != row * 32) records.Position = row * 32; records.ReadExactly(record); var start = BinaryPrimitives.ReadInt64LittleEndian(record); var length = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(8));
            source.Position = start; var take = (int)Math.Min(length, preview.Length); source.ReadExactly(preview.AsSpan(0, take));
            proxyIds.Add(record[26]==2?BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(28)):0);
            var proxyIndex=record[26]==2?-1:record[26]==1?BinaryPrimitives.ReadInt32LittleEndian(record.AsSpan(28)):(job.ProxyNodes.Count>0?(int)(row%job.ProxyNodes.Count):-1);
            var physicalLine=Math.Max(1,view.StartRow)+row;var bomSkip=physicalLine==1&&take>=3&&preview[0]==239&&preview[1]==187&&preview[2]==191?3:0;var account="";var password="";
            if(AccountPasswordFormat.TrySplit(preview.AsSpan(bomSkip,take-bomSkip),out var separator,out var delimiter)){account=Encoding.UTF8.GetString(preview,bomSkip,separator);password=Encoding.UTF8.GetString(preview,bomSkip+separator+delimiter,take-bomSkip-separator-delimiter);}else account=Encoding.UTF8.GetString(preview,bomSkip,take-bomSkip);
            var verificationMs=0;if(durations is not null){if(durations.Position!=row*4)durations.Position=row*4;durations.ReadExactly(index.AsSpan(0,4));verificationMs=BinaryPrimitives.ReadInt32LittleEndian(index);}
            var srpComputeUs=0;if(srpCompute is not null){if(srpCompute.Position!=row*4)srpCompute.Position=row*4;srpCompute.ReadExactly(index.AsSpan(0,4));srpComputeUs=BinaryPrimitives.ReadInt32LittleEndian(index);}
            result.Add(new() { Account=account,Password=password,Reason=MockDetail(record[25]),TimeoutDetail=record[24]==10?MockDetail(record[25]):"",VerificationElapsedMs=verificationMs,SrpComputeMicroseconds=srpComputeUs,TimeoutCount=record[27]>0?record[27]:record[24]==10?1:0,LineNumber = row + 1, Detail = MockDetail(record[25]), ProxyAddress = proxyIndex>=0&&proxyIndex<job.ProxyNodes.Count?job.ProxyNodes[proxyIndex].Address:"", Status = Categories[record[24]], ByteOffset = start, ByteLength = length, Preview = Encoding.UTF8.GetString(preview, 0, take).TrimStart('\uFEFF'), Truncated = length > take });
        }
        var addresses=history.ProxyAddresses(owner,id,proxyIds);for(var i=0;i<result.Count;i++)if(proxyIds[i]>0)result[i]=result[i] with{ProxyAddress=addresses.GetValueOrDefault(proxyIds[i],"")};
        AttachDeviceIds(owner,id,job.Folder,view.UseDevicePool,result);
        if(view.VerificationEvidenceVersion>0)VerificationEvidenceStore.Attach(job.Folder,result);
        var firstPhysicalLine=Math.Max(1,view.StartRow);for(var i=0;i<result.Count;i++)result[i]=result[i] with{LineNumber=firstPhysicalLine+result[i].LineNumber-1};
        return new() { Total = total, Page = page, PageSize = size, Rows = result, QueryMs = clock.Elapsed.TotalMilliseconds };
    }
    private DataFilePage LivePage(string owner,string id,Job job,DataFileView view,string category,long page,int size,Stopwatch clock,string query="")
    {
        MockLine[] snapshot;bool terminal;
        lock(sync)
        {
            terminal=!job.Finalizing&&job.View.State!="Running";
            // Separate bounded queues prevent common categories from evicting rare ones.
            IEnumerable<MockLine> candidates=category=="all"
                ?query.Length==0?job.LiveResults:job.LiveByCategory.Values.SelectMany(queue=>queue).OrderBy(item=>item.Row)
                :job.LiveByCategory.TryGetValue(Array.IndexOf(Categories,category),out var selected)?selected:Enumerable.Empty<MockLine>();
            snapshot=(query.Length==0?candidates.TakeLast(Math.Min(size,LiveResultCapacity)):candidates).ToArray();
        }
        if(terminal)return query.Length>0?Preview(owner,id,category,query):Page(owner,id,category,page,size);
        if(page!=1)return new(){Total=snapshot.Length,Page=page,PageSize=size,LiveCache=true,LiveCapacity=LiveResultCapacity,ReturnedTotal=view.RowsFinished,QueryMs=clock.Elapsed.TotalMilliseconds};
        var more=false;var rows=new List<DataFileRow>(Math.Min(snapshot.Length,LiveResultCapacity));var proxyIds=new List<int>(snapshot.Length);var deviceIds=new List<int>(snapshot.Length);var preview=new byte[1024];
        using var source=new FileStream(job.SourcePath,FileMode.Open,FileAccess.Read,FileShare.Read);
        foreach(var item in snapshot)
        {
            source.Position=item.Offset;var take=(int)Math.Min(item.Length,preview.Length);if(take>0)source.ReadExactly(preview.AsSpan(0,take));
            var bomSkip=item.Row==1&&take>=3&&preview[0]==239&&preview[1]==187&&preview[2]==191?3:0;var account="";var password="";
            if(AccountPasswordFormat.TrySplit(preview.AsSpan(bomSkip,take-bomSkip),out var separator,out var delimiter)){account=Encoding.UTF8.GetString(preview,bomSkip,separator);password=Encoding.UTF8.GetString(preview,bomSkip+separator+delimiter,take-bomSkip-separator-delimiter);}else account=Encoding.UTF8.GetString(preview,bomSkip,take-bomSkip);
            if(query.Length>0&&!string.Equals(account,query,StringComparison.Ordinal))continue;
            if(rows.Count>=Math.Min(size,LiveResultCapacity)){more=true;break;}
            var filteredEvidence=FilterTimeoutRawReason(item.Evidence,Categories[item.Status],view.DebugMode);var evidence=filteredEvidence is null?null:SoftwareDiagnostics.Sanitize(filteredEvidence,account,password);var reason=DisplayReason(evidence,item.Reason,evidence?.SoftwareError?.Category=="Fatal"?"原始响应见 errors.txt":"");var timeout=evidence?.TimeoutDetail??(item.Status==10?MockDetail(item.Reason):"");
            rows.Add(new(){ProxyCatalogId=item.ProxyIndex,DeviceCatalogId=item.DeviceIndex,Stage=evidence?.Stage,Ec=evidence?.Ec,Hsc=evidence?.Hsc,Au=evidence?.Au,SoftwareError=evidence?.SoftwareError,Account=account,Password=password,HttpStatus=evidence?.HttpStatus,HttpIsSimulated=evidence?.IsSimulated??false,BusinessCode=evidence?.BusinessCode??"",WebReview=evidence?.WebReview??"未执行",Reason=reason,AppleRawReason=AppleRawReason(evidence,Categories[item.Status],view.DebugMode),TimeoutDetail=timeout,VerificationElapsedMs=(int)Math.Clamp(Math.Round(item.VerificationElapsedMs),0,int.MaxValue),SrpComputeMicroseconds=item.SrpComputeMicroseconds,TimeoutCount=item.TimeoutCount,DeviceUsed=item.DeviceUsed,DeviceMaxUses=item.DeviceLimit,LineNumber=item.Row,Status=Categories[item.Status],ByteOffset=item.Offset,ByteLength=item.Length,Detail=reason,Preview=Encoding.UTF8.GetString(preview,0,take).TrimStart('\uFEFF'),Truncated=item.Length>take});
            proxyIds.Add(item.ProxyIndex);deviceIds.Add(item.DeviceIndex);
        }
        var addresses=history.ProxyAddresses(owner,id,proxyIds);var devices=history.DeviceDetails(owner,id,deviceIds);
        for(var i=0;i<rows.Count;i++)
        {
            if(proxyIds[i]>0)rows[i]=rows[i] with{ProxyAddress=addresses.GetValueOrDefault(proxyIds[i],"")};
            if(deviceIds[i]>0&&devices.TryGetValue(deviceIds[i],out var device))rows[i]=rows[i] with{DeviceId=device.Id,DeviceModel=device.Model,DeviceOsVersion=device.OsVersion};
        }
        return new(){Total=rows.Count,HasMore=more,Query=query,Page=1,PageSize=size,Rows=rows,LiveCache=true,LiveCapacity=LiveResultCapacity,ReturnedTotal=view.RowsFinished,QueryMs=clock.Elapsed.TotalMilliseconds};
    }
    public async Task<long> ExportAsync(string owner, string id, string category, Stream output, CancellationToken token, Action<long, long>? progress = null)
    {
        var exportClock = Stopwatch.StartNew();
        Category(category); var job = Find(owner, id); var view = Get(owner, id); VerifySource(job);
        if (view.State == "Running") throw new InvalidOperationException("Stop or finish the scan before exporting a stable prefix.");
        var total = category == "all" ? view.RowsCommitted : view.Counts.GetValueOrDefault(category);
        if (total == 0) { progress?.Invoke(0, 0); return 0; }
        using var records = new FileStream(Path.Combine(job.Folder, "rows.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
        using var selected = category == "all" || total==0 ? null : new FileStream(Path.Combine(job.Folder, category + ".idx"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536);
        using var source = new FileStream(job.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
        var buffer = new byte[65536]; var record = new byte[32]; var index = new byte[8]; long written = 0, rangeStart = -1, rangeLength = 0, rangeRows = 0, exportedRows = 0;
        void ExportCommitted()
        {
            lock (sync) { job.View = job.View with { LastExportBytes = written, LastExportRows = total, LastExportMs = exportClock.Elapsed.TotalMilliseconds, LastExportMiBPerSecond = exportClock.Elapsed.TotalSeconds > 0 ? written / 1048576d / exportClock.Elapsed.TotalSeconds : 0, LastExportCategory = category }; }
            Save(job);
        }
        async Task CopyRange()
        {
            if (rangeStart < 0 || rangeLength == 0) return;
            source.Position = rangeStart; var left = rangeLength;
            while (left > 0) { token.ThrowIfCancellationRequested(); var n = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), token); if (n == 0) throw new EndOfStreamException(); await output.WriteAsync(buffer.AsMemory(0, n), token); left -= n; written += n; progress?.Invoke(written, exportedRows); }
            exportedRows += rangeRows; progress?.Invoke(written, exportedRows);
        }
        if (total > 0 && total == view.RowsCommitted)
        {
            records.Position = 0; records.ReadExactly(record);
            rangeStart = BinaryPrimitives.ReadInt64LittleEndian(record);
            records.Position = (view.RowsCommitted - 1) * 32; records.ReadExactly(record);
            rangeRows = total; rangeLength = checked(BinaryPrimitives.ReadInt64LittleEndian(record) + BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(16)) - rangeStart);
            await CopyRange(); await output.FlushAsync(token); VerifySource(job); ExportCommitted(); return written;
        }
        for (long i = 0; i < total; i++)
        {
            token.ThrowIfCancellationRequested(); var row = i;
            if (selected is not null) { selected.ReadExactly(index); row = BinaryPrimitives.ReadInt64LittleEndian(index); }
            if (records.Position != row * 32) records.Position = row * 32; records.ReadExactly(record); var start = BinaryPrimitives.ReadInt64LittleEndian(record); var span = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(16));
            if (rangeStart >= 0 && start == rangeStart + rangeLength && rangeLength < 4 * 1024 * 1024) { rangeLength += span; rangeRows++; }
            else { await CopyRange(); rangeStart = start; rangeLength = span; rangeRows = 1; }
        }
        await CopyRange(); await output.FlushAsync(token); VerifySource(job); ExportCommitted(); return written;
    }
    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    public ValueTask DisposeAsync()
    {
        lock(disposalSync)
        {
            if(disposal is not null)return new ValueTask(disposal);
            Interlocked.Exchange(ref shutdownStarted,1);
            // Idle detection is synchronous. Never wait to acquire a busy
            // workspace mutex or delete temporary files on the window thread.
            if(Monitor.TryEnter(maintenanceSync))
            {
                try
                {
                    if(Monitor.TryEnter(sync))
                    {
                        try
                        {
                            var idle=jobs.Values.All(j=>j.Runner is null||j.Runner.IsCompletedSuccessfully)
                                &&exportRunners.Values.All(task=>task.IsCompletedSuccessfully)
                                &&DrainCheckpoints(jobs.Values).IsCompletedSuccessfully;
                            if(idle)
                            {
                                var failure=jobs.Values.Select(j=>j.PersistenceFailure).FirstOrDefault(e=>e is not null);
                                foreach(var job in jobs.Values)job.CommittedPreview.Clear();previewJob=null;
                                disposal=failure is null?Task.CompletedTask:Task.FromException(new IOException("任务检查点保存未完成，不能确认已保存。",failure));
                            }
                        }
                        finally { Monitor.Exit(sync); }
                    }
                }
                finally { Monitor.Exit(maintenanceSync); }
            }
            // Do not do filesystem cleanup under workspace/maintenance locks
            // or block the window thread, including the already-idle fast path.
            if(EphemeralHistory&&disposal is {IsCompletedSuccessfully:true})
                disposal=Task.Run(DeleteEphemeralHistory);
            return new ValueTask(disposal ??= Task.Run(DrainAndCloseAsync));
        }
    }
    private async Task DrainAndCloseAsync()
    {
        Task[] running;Job[] closing;
        lock(maintenanceSync)
        lock(sync)
        {
            closing=jobs.Values.ToArray();
            running=closing.Where(job=>job.Runner is not null).Select(job=>job.Runner!)
                .Concat(exportRunners.Values).ToArray();
        }
        // Stop admission using the existing graceful-stop path. Do NOT cancel
        // the workspace token while a worker/export is still doing its work.
        foreach(var job in closing)
            if(job.View.State=="Running"&&job.StopRequested is not null)Cancel(job.Owner,job.View.Id);
        try { await Task.WhenAll(running).ConfigureAwait(false); }
        finally { await DrainCheckpoints(closing).ConfigureAwait(false); }
        lock(sync){foreach(var job in closing)job.CommittedPreview.Clear();previewJob=null;}
        stopping.Cancel();
        var failure=closing.Select(job=>job.PersistenceFailure).FirstOrDefault(error=>error is not null);
        if(failure is not null) throw new IOException("任务检查点保存未完成，不能确认已保存。",failure);
        DeleteEphemeralHistory();
    }
    private void DeleteEphemeralHistory()
    {
        // Only our own temporary catalogue; never results or persistent history.
        if(EphemeralHistory)
            foreach(var suffix in new[]{"-wal","-shm","-journal",""})File.Delete(history.Path+suffix);
    }
    // A completed task keeps only a small immutable diagnostic snapshot. This
    // separate helper's closure must never capture the live pipeline context.
    private static Func<OrderedCommitSample> FreezeOrderedCounters(OrderedCommitSample snapshot)
        => () => snapshot;

    private sealed class Job
    {
        public readonly Dictionary<string,CommittedPreviewEntry> CommittedPreview=new();public long PreviewReadCount,PreviewRowsLoaded,PreviewCacheHits,CommittedCountFallbacks;
        public int SimulationGateReleased;public bool Finalizing;public double FinalizingSpeed;public Dictionary<string,long>? DurableCounts;public OrderedCheckpointWriter<Persisted>? Checkpoints,MetadataCheckpoints;public long CheckpointVersion,LastCheckpointTimestamp;public Exception? PersistenceFailure;public readonly CheckpointPersistenceObservation CheckpointObservation=new();
        public FileSimulationRequest? RunOptions;public Task? Runner;public RequestStageRunner? RequestStages;public Func<long>? StallDequeued;public Func<(long Read,long Finished,int InFlight)>? StallCounters;public Func<OrderedCommitSample>? StallOrderedCounters;public Func<int?>? StallResultQueueCount;public System.Collections.Concurrent.ConcurrentDictionary<string,int>? LiveStages;
        public string Owner = "", Folder = "", SourcePath = ""; public long ModifiedTicks;public TaskCompletionSource? PauseSignal;
        public DevicePool? Devices;public DevicePoolSnapshot? DeviceBaseline;public long DeviceUses;
        public ExpiringProxyPool? LivePool;public Func<int,CancellationToken,Task<IReadOnlyList<ProxyPoolNode>>>? Refill;
        public Job? PreflightSource;public List<ProxyPoolNode> ProxyNodes = [];public Queue<MockLine> LiveResults=[];public Dictionary<int,Queue<MockLine>> LiveByCategory=[]; public DataFileView View = new(); public CancellationTokenSource? Cancellation;public CancellationTokenSource? StopRequested;
    }
    private sealed record Persisted { public FileSimulationRequest? Options{get;init;} public string Owner{get;init;}="";public List<ProxyPoolNode> ProxyNodes { get; init; } = []; public DataFileView View { get; init; } = new(); public string SourcePath { get; init; } = ""; public long ModifiedTicks { get; init; } }
}
