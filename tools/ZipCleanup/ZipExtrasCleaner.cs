using System;
using System.IO;
using System.Text;
using System.Security.Cryptography;
using System.Diagnostics;

// Compressed payload is streamed unchanged. Removing a directory record does not
// securely erase its orphaned local record; this tool is not a secure-erasure tool.
public static class ZipExtrasCleaner
{
 public sealed class Result { public string OutputPath;public long Removed,Kept; }
 sealed class Layout { public long CentralOffset,CentralSize,Count,EocdOffset,Zip64Offset;public byte[] Eocd,Zip64,Locator; }
 sealed class ScanResult { public long Removed,Kept,KeptBytes;public string Digest; }
 static ushort U16(byte[] b,int at){return BitConverter.ToUInt16(b,at);}
 static uint U32(byte[] b,int at){return BitConverter.ToUInt32(b,at);}
 static long U64(byte[] b,int at){ulong n=BitConverter.ToUInt64(b,at);if(n>long.MaxValue)throw new InvalidDataException("压缩包偏移量超出支持范围。");return (long)n;}
 static void Put(byte[] b,int at,ushort v){Buffer.BlockCopy(BitConverter.GetBytes(v),0,b,at,2);}
 static void Put(byte[] b,int at,uint v){Buffer.BlockCopy(BitConverter.GetBytes(v),0,b,at,4);}
 static void Put64(byte[] b,int at,long v){Buffer.BlockCopy(BitConverter.GetBytes((ulong)v),0,b,at,8);}
 static byte[] Read(Stream s,int n){byte[] b=new byte[n];int at=0,k;while(at<n&&(k=s.Read(b,at,n-at))>0)at+=k;if(at!=n)throw new InvalidDataException("压缩包数据不完整，未发布清理结果。");return b;}
 static Layout Inspect(FileStream source)
 {
  if(source.Length<22)throw new InvalidDataException("文件不是完整的ZIP压缩包。");
  int tailSize=(int)Math.Min(source.Length,65557);source.Position=source.Length-tailSize;byte[] tail=Read(source,tailSize);int found=-1;
  for(int i=tail.Length-22;i>=0;i--)if(U32(tail,i)==0x06054b50&&i+22+U16(tail,i+20)==tail.Length){found=i;break;}
  if(found<0)throw new InvalidDataException("未找到ZIP目录结尾；不处理分卷或不完整文件。");
  Layout l=new Layout();l.EocdOffset=source.Length-tailSize+found;l.Eocd=new byte[tail.Length-found];Buffer.BlockCopy(tail,found,l.Eocd,0,l.Eocd.Length);
  if(U16(l.Eocd,4)!=0||U16(l.Eocd,6)!=0||U16(l.Eocd,8)!=U16(l.Eocd,10))throw new InvalidDataException("不支持分卷压缩包，请先合并为单个ZIP。");
  l.Count=U16(l.Eocd,10);l.CentralSize=U32(l.Eocd,12);l.CentralOffset=U32(l.Eocd,16);long directoryEnd=l.EocdOffset;
  if(l.EocdOffset>=20)
  {
   source.Position=l.EocdOffset-20;byte[] locator=Read(source,20);
   if(U32(locator,0)==0x07064b50)
   {
    if(U32(locator,4)!=0||U32(locator,16)!=1)throw new InvalidDataException("不支持分卷ZIP64压缩包。");
    l.Locator=locator;l.Zip64Offset=U64(locator,8);if(l.Zip64Offset>l.EocdOffset-76)throw new InvalidDataException("ZIP64目录位置无效。");
    source.Position=l.Zip64Offset;byte[] start=Read(source,12);long size=U64(start,4);if(U32(start,0)!=0x06064b50||size<44||size>1048576||l.Zip64Offset+size+12!=l.EocdOffset-20)throw new InvalidDataException("ZIP64目录结构无效或带有不支持的扩展。");
    source.Position=l.Zip64Offset;l.Zip64=Read(source,checked((int)size+12));
    if(U32(l.Zip64,16)!=0||U32(l.Zip64,20)!=0||U64(l.Zip64,24)!=U64(l.Zip64,32))throw new InvalidDataException("不支持分卷ZIP64压缩包。");
    l.Count=U64(l.Zip64,32);l.CentralSize=U64(l.Zip64,40);l.CentralOffset=U64(l.Zip64,48);directoryEnd=l.Zip64Offset;
   }
  }
  if((l.Count==65535||l.CentralSize==uint.MaxValue||l.CentralOffset==uint.MaxValue)&&l.Zip64==null)throw new InvalidDataException("ZIP64目录缺失。");
  if(l.CentralOffset<0||l.CentralOffset>directoryEnd||l.CentralSize<0||l.CentralSize!=directoryEnd-l.CentralOffset)throw new InvalidDataException("ZIP目录边界不一致，或存在不支持的目录数字签名。");
  return l;
 }
 static uint Crc(byte[] bytes){uint c=0xffffffff;foreach(byte b in bytes){c^=b;for(int i=0;i<8;i++)c=(c&1)!=0?(c>>1)^0xedb88320:c>>1;}return ~c;}
 static string EntryName(byte[] record)
 {
  int n=U16(record,28),extra=U16(record,30);byte[] name=new byte[n];Buffer.BlockCopy(record,46,name,0,n);
  if((U16(record,8)&0x800)!=0)return new UTF8Encoding(false,true).GetString(name);
  int pos=46+n,end=pos+extra;
  while(pos+4<=end)
  {
   int id=U16(record,pos),size=U16(record,pos+2);pos+=4;if(pos+size>end)throw new InvalidDataException("ZIP扩展字段损坏。");
   if(id==0x7075&&size>=5&&record[pos]==1&&U32(record,pos+1)==Crc(name))return new UTF8Encoding(false,true).GetString(record,pos+5,size-5);pos+=size;
  }
  try{return Encoding.GetEncoding(936).GetString(name);}catch(NotSupportedException){return Encoding.ASCII.GetString(name);}
 }
 static bool Remove(string name)
 {
  name=name.Replace('\\','/');while(name.StartsWith("./",StringComparison.Ordinal))name=name.Substring(2);
  return name.Equals("导出说明.txt",StringComparison.OrdinalIgnoreCase)||name.Equals("异常行清单.txt",StringComparison.OrdinalIgnoreCase)||name=="导出说明"||name=="异常行清单";
 }
 static ScanResult Scan(FileStream source,Layout l,Stream target)
 {
  source.Position=l.CentralOffset;ScanResult r=new ScanResult();
  using(SHA256 sha=SHA256.Create())
  {
   for(long index=0;index<l.Count;index++)
   {
    if(source.Position>l.CentralOffset+l.CentralSize-46)throw new InvalidDataException("ZIP目录条数或边界损坏。");byte[] head=Read(source,46);if(U32(head,0)!=0x02014b50)throw new InvalidDataException("ZIP文件目录格式错误。");
    int variable=U16(head,28)+U16(head,30)+U16(head,32);if(variable>l.CentralOffset+l.CentralSize-source.Position)throw new InvalidDataException("ZIP文件目录长度错误。");
    byte[] record=new byte[46+variable];Buffer.BlockCopy(head,0,record,0,46);byte[] body=Read(source,variable);Buffer.BlockCopy(body,0,record,46,variable);
    if(Remove(EntryName(record)))r.Removed++;
    else{r.Kept++;r.KeptBytes+=record.Length;sha.TransformBlock(record,0,record.Length,record,0);if(target!=null)target.Write(record,0,record.Length);}
   }
   if(source.Position!=l.CentralOffset+l.CentralSize)throw new InvalidDataException("ZIP目录末端不一致。");sha.TransformFinalBlock(new byte[0],0,0);r.Digest=Convert.ToBase64String(sha.Hash);
  }
  return r;
 }
 public static Result Clean(string zipPath)
 {
  zipPath=Path.GetFullPath(zipPath);if(!File.Exists(zipPath))throw new FileNotFoundException("未找到指定的ZIP压缩包。");if(!Path.GetExtension(zipPath).Equals(".zip",StringComparison.OrdinalIgnoreCase))throw new ArgumentException("请选择ZIP压缩包。");
  using(FileStream source=new FileStream(zipPath,FileMode.Open,FileAccess.Read,FileShare.Read,1048576))
  {
   Console.WriteLine("正在检查压缩包，只移除根目录的导出说明和异常行清单……");Layout l=Inspect(source);ScanResult before=Scan(source,l,null);
   if(before.Removed==0){Console.WriteLine("压缩包中没有这两个附加文件，无需处理；原包未改动。");return new Result{OutputPath=zipPath,Removed=0,Kept=before.Kept};}
   string folder=Path.Combine(Path.GetDirectoryName(zipPath),"已清理");Directory.CreateDirectory(folder);string final=Path.Combine(folder,Path.GetFileName(zipPath));if(File.Exists(final))throw new IOException("已清理目录存在同名文件，为避免覆盖已停止；请先移走旧副本。");
   if(new DriveInfo(Path.GetPathRoot(final)).AvailableFreeSpace<source.Length+64L*1024*1024)throw new IOException("剩余磁盘空间不足，至少需要容纳一份ZIP副本并预留64MiB。");
   string part=final+"."+Guid.NewGuid().ToString("N")+".partial";bool own=false;Stopwatch clock=Stopwatch.StartNew();long last=0;
   try
   {
    using(FileStream output=new FileStream(part,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,1048576))
    {
     own=true;source.Position=0;byte[] buffer=new byte[1048576];long copied=0;
     while(copied<l.CentralOffset)
     {
      int n=source.Read(buffer,0,(int)Math.Min(buffer.Length,l.CentralOffset-copied));if(n==0)throw new InvalidDataException("复制时压缩包意外结束。");output.Write(buffer,0,n);copied+=n;
      if(clock.ElapsedMilliseconds-last>=500){last=clock.ElapsedMilliseconds;double pct=copied*99.0/Math.Max(1,l.CentralOffset);int filled=(int)(pct*30/100);Console.Write("\r["+new string('#',filled)+new string('-',30-filled)+"] "+pct.ToString("F1",System.Globalization.CultureInfo.InvariantCulture)+"% 已复制 "+(copied/1048576)+" / "+(l.CentralOffset/1048576)+" MiB     ");}
     }
     ScanResult after=Scan(source,l,output);if(after.Digest!=before.Digest||after.Kept!=before.Kept||after.Removed!=before.Removed)throw new InvalidDataException("保留文件的目录校验失败，未发布清理结果。");
     long directoryEnd=output.Position;byte[] end=(byte[])l.Eocd.Clone();
     if(l.Zip64!=null)
     {
      byte[] z=(byte[])l.Zip64.Clone();Put64(z,24,after.Kept);Put64(z,32,after.Kept);Put64(z,40,after.KeptBytes);Put64(z,48,l.CentralOffset);output.Write(z,0,z.Length);
      byte[] locator=(byte[])l.Locator.Clone();Put64(locator,8,directoryEnd);output.Write(locator,0,locator.Length);Put(end,8,(ushort)65535);Put(end,10,(ushort)65535);Put(end,12,uint.MaxValue);Put(end,16,uint.MaxValue);
     }
     else{Put(end,8,(ushort)after.Kept);Put(end,10,(ushort)after.Kept);Put(end,12,(uint)after.KeptBytes);Put(end,16,(uint)l.CentralOffset);}
     output.Write(end,0,end.Length);output.Flush(true);
     Layout check=Inspect(output);ScanResult checkedRecords=Scan(output,check,null);
     if(checkedRecords.Removed!=0||checkedRecords.Kept!=before.Kept||checkedRecords.Digest!=before.Digest)throw new InvalidDataException("清理后目录验证失败，未发布结果。");
    }
    try{File.Move(part,final);own=false;}catch(IOException){throw new IOException("无法发布副本，可能已有同名文件或目标目录不可写；原包不变。");}
    Console.WriteLine("\r[##############################] 100.0% 清理完成                    ");Console.WriteLine("已移除附加文件："+before.Removed+" 个；保留其他条目："+before.Kept+" 个。");Console.WriteLine("分类TXT名称、内容和压缩数据不变；原ZIP未改动。");
    return new Result{OutputPath=final,Removed=before.Removed,Kept=before.Kept};
   }
   finally{if(own&&File.Exists(part))File.Delete(part);}
  }
 }
}
