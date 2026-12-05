using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Node.Contracts;
namespace Node.Host;
internal static class SettingsContract
{
 internal static object Run()
 {
  var root=Path.Combine(Path.GetTempPath(),"settings-contract-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
  var data=Environment.GetEnvironmentVariable("NODE_DATA_DIR");var settings=Environment.GetEnvironmentVariable("NODE_SETTINGS_DIR");
  try
  {
   var oldRoot=Path.Combine(root,"old-data");var global=Path.Combine(root,"global");Environment.SetEnvironmentVariable("NODE_DATA_DIR",oldRoot);Environment.SetEnvironmentVariable("NODE_SETTINGS_DIR",global);
   var value=new ProxyApiSettings{ListenPort=8999,SourceUrl="https://provider.example.test/api",Concurrency=1234,RetryCount=3,TimeoutSeconds=17,StartRow=123,PublicHeadersThroughProxy=false,PublicHeaderReuse=11,ProxyMaxUses=9,DeviceMaxUses=77,DeviceCooldownSeconds=2,SkipAfterAccountSuccess=true,LowIpMode=false,DebugMode=true};
   var legacy=Path.Combine(oldRoot,"settings",Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("self")))+".json");Directory.CreateDirectory(Path.GetDirectoryName(legacy)!);File.WriteAllBytes(legacy,JsonSerializer.SerializeToUtf8Bytes(value,new JsonSerializerOptions(JsonSerializerDefaults.Web)));var original=SHA256.HashData(File.ReadAllBytes(legacy));
   var store=new ProxyApiSettingsStore();var migrated=store.Load("self");var allFields=migrated==value&&new ProxyApiSettingsStore().Load("self")==value;
   Environment.SetEnvironmentVariable("NODE_DATA_DIR",Path.Combine(root,"another-version-data"));var acrossVersions=new ProxyApiSettingsStore().Load("self")==value;
   var blocked=Path.Combine(root,"not-a-directory");File.WriteAllText(blocked,"fixture");Environment.SetEnvironmentVariable("NODE_SETTINGS_DIR",blocked);var failed=false;try{new ProxyApiSettingsStore().Save("self",value);}catch(Exception error)when(error is IOException or UnauthorizedAccessException){failed=true;}
   var kept=original.SequenceEqual(SHA256.HashData(File.ReadAllBytes(legacy)));
   if(!allFields||!acrossVersions||!failed||!kept)throw new InvalidOperationException("Global settings contract failed.");
   return new{defaultPort=new ProxyApiSettings().ListenPort,defaultDirectory=ProxyApiSettingsStore.DefaultDirectory,allFieldsRoundTrip=allFields,crossVersionSettings=acrossVersions,writeFailureReported=failed,legacyUnchanged=kept};
  }
  finally{Environment.SetEnvironmentVariable("NODE_DATA_DIR",data);Environment.SetEnvironmentVariable("NODE_SETTINGS_DIR",settings);Directory.Delete(root,true);}
 }
}
