using OfflineTaskUiHost;
using System.Net;
using System.Net.Http;

int count=0;
void Check(bool value,string name){if(!value)throw new Exception("FAIL "+name);count++;Console.WriteLine("PASS "+name);}
void Reject(string origin,string path,string name)
{
    try{using var request=DesktopDownloadRequest.Create(origin,path,"FIXTURE_TOKEN");}
    catch(InvalidOperationException){Check(true,name);return;}
    throw new Exception("FAIL accepted "+name);
}
using(var request=DesktopDownloadRequest.Create("http://127.0.0.1:8776","/file-exports/FIXTURE/download","FIXTURE_TOKEN"))
{
 Check(request.RequestUri!.AbsoluteUri=="http://127.0.0.1:8776/file-exports/FIXTURE/download","same_origin_url");
 Check(request.Method==HttpMethod.Get,"get_only");
 Check(request.Headers.GetValues("X-Node-Token").Single()=="FIXTURE_TOKEN","authentication_header");
 Check(!request.RequestUri.AbsoluteUri.Contains("FIXTURE_TOKEN"),"token_not_in_url");
}
using(var request=DesktopDownloadRequest.Create("https://localhost:443","/file-exports/FIXTURE/download",""))
 Check(request.RequestUri!.Scheme=="https","https_allowed");
Reject("file:///tmp","/file-exports/FIXTURE/download","non_http_rejected");
Reject("http://127.0.0.1:8776","https://example.invalid/file-exports/FIXTURE/download","absolute_remote_rejected");
Reject("http://127.0.0.1:8776","//example.invalid/file-exports/FIXTURE/download","protocol_relative_rejected");
Reject("http://127.0.0.1:8776","/other/resource","unexpected_path_rejected");
Reject("http://127.0.0.1:8776","/file-exports/FIXTURE/download#secret","fragment_rejected");
Reject("http://127.0.0.1:8776","","empty_path_rejected");
Reject("http://127.0.0.1:8776","file-exports/FIXTURE/download","unrooted_path_rejected");
using(var client=new HttpClient(new FixtureHandler()))
using(var request=DesktopDownloadRequest.Create("http://localhost:8776","/file-exports/FIXTURE/download","FIXTURE_TOKEN"))
using(var response=await client.SendAsync(request))
 Check(response.StatusCode==HttpStatusCode.OK && await response.Content.ReadAsStringAsync()=="SYNTHETIC_CONTENT","authenticated_in_memory_transport");
Console.WriteLine($"TOTAL {count} PASS; no network requests issued");

sealed class FixtureHandler : HttpMessageHandler
{
 protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
 {
  var authenticated=request.Headers.TryGetValues("X-Node-Token",out var values)&&values.Single()=="FIXTURE_TOKEN";
  return Task.FromResult(new HttpResponseMessage(authenticated?HttpStatusCode.OK:HttpStatusCode.Unauthorized){Content=new StringContent("SYNTHETIC_CONTENT")});
 }
}
