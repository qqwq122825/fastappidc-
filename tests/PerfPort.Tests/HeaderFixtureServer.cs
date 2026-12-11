using System.Net;
using System.Net.Sockets;
using System.Text;
/// <summary>Local HTTP/1.1 fixture for /v3/get_headers. It answers the first request on the
/// first connection, reads the second request on that connection and then closes without a
/// single response byte (an idle keep-alive kill), and answers everything after that.</summary>
internal sealed class HeaderFixtureServer:IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop=new();
    private int connections,requests;
    public HeaderFixtureServer(int port){listener=new TcpListener(IPAddress.Loopback,port);listener.Start();Origin="http://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;_=AcceptLoop();}
    public string Origin {get;}
    public int Connections=>Volatile.Read(ref connections);
    public int Requests=>Volatile.Read(ref requests);
    internal static Task<HeaderFixtureServer> StartAsync()=>Task.FromResult(new HeaderFixtureServer(0));

    private async Task AcceptLoop()
    {
        while(!stop.IsCancellationRequested)
        {
            TcpClient connection;
            try{connection=await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);}
            catch{return;}
            _=Serve(connection,Interlocked.Increment(ref connections));
        }
    }

    private async Task Serve(TcpClient connection,int index)
    {
        using(connection)
        {
            var stream=connection.GetStream();
            var pending=new List<byte>(8192);
            var chunk=new byte[8192];
            var onConnection=0;
            try
            {
                while(!stop.IsCancellationRequested)
                {
                    int end;
                    while((end=HeaderEnd(pending))<0)
                    {
                        var read=await stream.ReadAsync(chunk,stop.Token).ConfigureAwait(false);
                        if(read<=0)return;
                        pending.AddRange(chunk.AsSpan(0,read).ToArray());
                    }
                    var head=Encoding.ASCII.GetString(pending.GetRange(0,end+4).ToArray());
                    pending.RemoveRange(0,end+4);
                    var length=ContentLength(head);
                    while(pending.Count<length)
                    {
                        var read=await stream.ReadAsync(chunk,stop.Token).ConfigureAwait(false);
                        if(read<=0)return;
                        pending.AddRange(chunk.AsSpan(0,read).ToArray());
                    }
                    pending.RemoveRange(0,length);
                    onConnection++;Interlocked.Increment(ref requests);
                    // First connection, second request: die after the request was read and
                    // before any response byte, exactly like an upstream idle-timeout close.
                    if(index==1&&onConnection==2)return;
                    var body=Encoding.UTF8.GetBytes($"{{\"result\":\"Headers\",\"X-Apple-I-MD\":\"am-{Requests}\",\"X-Apple-I-MD-M\":\"mdm-{Requests}\",\"X-Apple-I-MD-RINFO\":\"1\"}}");
                    var headBytes=Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nConnection: keep-alive\r\nContent-Length: "+body.Length+"\r\n\r\n");
                    await stream.WriteAsync(headBytes,stop.Token).ConfigureAwait(false);
                    await stream.WriteAsync(body,stop.Token).ConfigureAwait(false);
                    await stream.FlushAsync(stop.Token).ConfigureAwait(false);
                }
            }
            catch{/* the fixture closes connections on purpose */}
        }
    }

    private static int HeaderEnd(List<byte> data)
    {
        for(var i=0;i+3<data.Count;i++)
            if(data[i]==13&&data[i+1]==10&&data[i+2]==13&&data[i+3]==10)return i;
        return -1;
    }
    private static int ContentLength(string head)
    {
        foreach(var line in head.Split('\n'))
            if(line.StartsWith("Content-Length:",StringComparison.OrdinalIgnoreCase))
                return int.TryParse(line[15..].Trim(),out var value)?value:0;
        return 0;
    }

    public ValueTask DisposeAsync()
    {
        stop.Cancel();listener.Stop();return ValueTask.CompletedTask;
    }
}
/// <summary>Accepts connections and never answers, so a caller must cut it loose on its own
/// per-endpoint budget instead of waiting for the whole stage budget.</summary>
internal sealed class BlackHoleServer:IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource stop=new();
    private readonly List<TcpClient> held=[];
    public BlackHoleServer(){listener=new TcpListener(IPAddress.Loopback,0);listener.Start();Origin="http://127.0.0.1:"+((IPEndPoint)listener.LocalEndpoint).Port;_=AcceptLoop();}
    public string Origin {get;}
    private async Task AcceptLoop()
    {
        while(!stop.IsCancellationRequested)
        {
            try{var connection=await listener.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);lock(held)held.Add(connection);}
            catch{return;}
        }
    }
    public ValueTask DisposeAsync()
    {
        stop.Cancel();listener.Stop();lock(held){foreach(var item in held)item.Dispose();held.Clear();}
        return ValueTask.CompletedTask;
    }
}
