using System.Reflection;
using System.Text;
using Node.Engine;
internal static class EncodingRegressionChecks
{
    internal static void Run()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var folder=Path.Combine(Path.GetTempPath(),"encoding-regression-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(folder);
        try
        {
            var normalize=typeof(DataFileWorkspace).Assembly.GetType("Node.Engine.UploadTextEncoding")!.GetMethod("NormalizeLocalCopy",BindingFlags.Static|BindingFlags.NonPublic)!;
            var text="fixture@example.invalid----帳號密碼測試\n";
            foreach(var code in new[]{65001,950,54936,1200,1201})
            {
                var encoding=code is 1200 or 1201?new UnicodeEncoding(code==1201,true,true):Encoding.GetEncoding(code);
                var bytes=encoding.GetPreamble().Concat(encoding.GetBytes(text)).ToArray();
                var input=Path.Combine(folder,code+".txt");File.WriteAllBytes(input,bytes);
                var result=normalize.Invoke(null,new object?[]{input,input+".utf8",(long)bytes.Length,null,CancellationToken.None})!;
                var path=(string)result.GetType().GetProperty("Path")!.GetValue(result)!;
                if(File.ReadAllText(path,Encoding.UTF8).TrimStart('\uFEFF')!=text)throw new Exception("Encoding roundtrip regression: "+code);
                if(!File.ReadAllBytes(input).SequenceEqual(bytes))throw new Exception("Upload source was modified in place: "+code);
            }
            // A multi-byte character straddling the probe boundary must not be
            // reported as a legacy encoding and must not trigger a conversion.
            var prefix=new byte[1048575];Array.Fill(prefix,(byte)'a');for(var i=63;i<prefix.Length;i+=64)prefix[i]=(byte)'\n';
            var boundary=prefix.Concat(Encoding.UTF8.GetBytes("測\n")).ToArray();
            var file=Path.Combine(folder,"boundary.txt");File.WriteAllBytes(file,boundary);
            var fast=normalize.Invoke(null,new object?[]{file,file+".utf8",(long)boundary.Length,null,CancellationToken.None})!;
            if((bool)fast.GetType().GetProperty("Converted")!.GetValue(fast)!)throw new Exception("UTF8 probe boundary caused legacy conversion");
            // Invalid UTF-8 must still be detected as non-UTF8 rather than throwing.
            var invalid=Path.Combine(folder,"invalid.txt");File.WriteAllBytes(invalid,[0xC3,0x28,0xFF,0x2D,0x2D,0x2D,0x2D,0x41]);
            var legacy=normalize.Invoke(null,new object?[]{invalid,invalid+".utf8",8L,null,CancellationToken.None})!;
            var label=(string)legacy.GetType().GetProperty("Label")!.GetValue(legacy)!;
            if(label.Length==0)throw new Exception("Invalid UTF-8 probe lost its encoding label");
        }
        finally{Directory.Delete(folder,true);}
    }
}
