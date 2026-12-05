using System.Text;

namespace Node.Host;

internal static class RecoveryBatch
{
    internal const string FileName="闪退恢复-选择任务导出全部分类.bat";
    internal static string DataRoot()
    {
        var configured=Environment.GetEnvironmentVariable("NODE_DATA_DIR");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(configured)?Path.Combine(AppContext.BaseDirectory,"data"):configured);
    }
    internal static string Ensure()
    {
        var data=DataRoot();Directory.CreateDirectory(data);var path=Path.Combine(data,FileName);
        using var resource=typeof(RecoveryBatch).Assembly.GetManifestResourceStream("Node.Host.RecoveryExport.bat")??throw new InvalidOperationException("恢复脚本资源缺失。");using var reader=new StreamReader(resource,Encoding.UTF8,true);var text=reader.ReadToEnd();
        File.WriteAllText(path,text.Replace("\r\n","\n").Replace("\n","\r\n"),new UTF8Encoding(true));return path;
    }
}
