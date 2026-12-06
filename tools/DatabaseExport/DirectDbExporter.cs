using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;

public static class DirectDbExporter
{
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] path,out IntPtr db,int flags,IntPtr vfs);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_busy_timeout(IntPtr db,int ms);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_errmsg(IntPtr db);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_prepare_v2(IntPtr db,byte[] sql,int length,out IntPtr stmt,IntPtr tail);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr stmt);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr stmt);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern long sqlite3_column_int64(IntPtr stmt,int col);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text(IntPtr stmt,int col);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_column_bytes(IntPtr stmt,int col);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern int sqlite3_bind_text(IntPtr stmt,int col,byte[] text,int length,IntPtr destroy);
 [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ProgressCallback(IntPtr state);
 [DllImport("e_sqlite3",CallingConvention=CallingConvention.Cdecl)] static extern void sqlite3_progress_handler(IntPtr db,int operations,ProgressCallback callback,IntPtr state);
 const string Valid="result NOT IN ('Empty','InvalidUtf8','TooLong') AND account IS NOT NULL AND account<>'' AND password IS NOT NULL AND password<>'' AND instr(account,char(0))=0 AND instr(password,char(0))=0 AND instr(account,char(9))=0 AND instr(password,char(9))=0 AND instr(account,char(10))=0 AND instr(password,char(10))=0 AND instr(account,char(13))=0 AND instr(password,char(13))=0";
 static readonly Encoding Utf8=new UTF8Encoding(false,true);
 sealed class Group { public string Name; public long Total,Good; }
 public sealed class Result { public string ZipPath; public long Rows,Credentials,Incomplete,Excluded; }
 static byte[] Z(string s){return Utf8.GetBytes(s+"\0");}
 static string Text(IntPtr s,int col){int n=sqlite3_column_bytes(s,col);if(n==0)return "";if(n>64*1024*1024)throw new InvalidDataException("数据库字段过大，已停止导出。");byte[] b=new byte[n];Marshal.Copy(sqlite3_column_text(s,col),b,0,n);return Utf8.GetString(b);}
 static string Escape(string s){return s.Replace("\\","\\\\").Replace("\0","\\0").Replace("\t","\\t").Replace("\r","\\r").Replace("\n","\\n");}
 static void Check(IntPtr db,int rc){if(rc!=0)throw new IOException("只读数据库访问失败，错误码："+rc+"。");}
 static IntPtr Prepare(IntPtr db,string sql){IntPtr s;Check(db,sqlite3_prepare_v2(db,Z(sql),-1,out s,IntPtr.Zero));return s;}
 static void Exec(IntPtr db,string sql){IntPtr s=Prepare(db,sql);try{int rc=sqlite3_step(s);if(rc!=101)Check(db,rc);}finally{sqlite3_finalize(s);}}
 static string Safe(string name){StringBuilder b=new StringBuilder();foreach(char c in name)b.Append(c<' '||"<>:\"/\\|?*".IndexOf(c)>=0?'_':c);return b.Length==0?"未知分类":b.ToString(0,Math.Min(80,b.Length));}
 static StreamWriter Writer(Stream stream){return new StreamWriter(stream,Utf8,65536);}
 static readonly string[] Categories={"PasswordCorrect","PasswordIncorrect","NotActivated","Locked","TwoFactor","NotExists","Timeout","Other"};
 static readonly string[] Labels={"密码正确","密码错误","未激活","锁定","双重验证","不存在","超时","其他"};
 static string Label(string category){int n=Array.IndexOf(Categories,category);return n>=0?Labels[n]:"未知分类";}
 static string Name(string stamp,string category,long count){return stamp+"_"+Label(category)+"("+count.ToString(CultureInfo.InvariantCulture)+")_账号密码.txt";}
 static void WriteRows(IntPtr db,Group group,StreamWriter output,StreamWriter invalid,Action advanced)
 {
  IntPtr rows=Prepare(db,"SELECT line,account,password,result,CASE WHEN "+Valid+" THEN 1 ELSE 0 END FROM results WHERE result=$category ORDER BY line");
  try
  {
   byte[] category=Utf8.GetBytes(group.Name);Check(db,sqlite3_bind_text(rows,1,category,category.Length,new IntPtr(-1)));int rc;
   while((rc=sqlite3_step(rows))==100)
   {
    string account=Text(rows,1),password=Text(rows,2);
    if(sqlite3_column_int64(rows,4)==1){output.Write(account);output.Write("----");output.Write(password);output.Write("\r\n");}
    else
    {
     if(invalid==null)throw new InvalidDataException("数据快照计数不一致，未发布导出文件。");
     invalid.Write(sqlite3_column_int64(rows,0).ToString(CultureInfo.InvariantCulture));invalid.Write('\t');invalid.Write(Label(group.Name));invalid.Write('\t');invalid.Write(Escape(account));invalid.Write('\t');invalid.Write(Escape(password));
     invalid.Write("\t账号或密码缺失，或包含不能写入账号密码TXT的控制字符；原落库行未修改。\r\n");
    }
    advanced();
   }
   if(rc!=101)Check(db,rc);
  }
  finally{sqlite3_finalize(rows);}
 }
 public static Result Export(string database,string outputRoot)
 {
  database=Path.GetFullPath(database);outputRoot=Path.GetFullPath(outputRoot);if(!File.Exists(database))throw new FileNotFoundException("未找到任务数据库。");Directory.CreateDirectory(outputRoot);
  string stamp=DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd_HH-mm-ss",CultureInfo.InvariantCulture);
  string unique=Guid.NewGuid().ToString("N"),part=Path.Combine(outputRoot,unique+".partial"),reject=Path.Combine(outputRoot,unique+".异常清单.partial");IntPtr db=IntPtr.Zero;bool ownPart=false,ownRejected=false;
  Stopwatch clock=Stopwatch.StartNew();long lastBeat=0,knownRows=0,processed=0;int pulse=0;string phase="统计分类";
  Action report=delegate {
   if(phase=="统计分类"){int tick=pulse++%20;Console.Write("\r["+new string('.',tick)+">"+new string(' ',19-tick)+"] 正在扫描数据库、统计分类，已用时 "+clock.Elapsed.TotalSeconds.ToString("F0",CultureInfo.InvariantCulture)+" 秒     ");}
   else{double pct=phase=="导出完成"?100:knownRows>0?Math.Min(99.9,processed*100.0/knownRows):0;int fill=(int)(pct*30/100);Console.Write("\r["+new string('#',fill)+new string('-',30-fill)+"] "+pct.ToString("F1",CultureInfo.InvariantCulture)+"% 已处理 "+processed+" / "+knownRows+" 行 · "+phase+"       ");}
  };
  ProgressCallback heartbeat=delegate(IntPtr ignored){try{if(clock.ElapsedMilliseconds-lastBeat>=2000){lastBeat=clock.ElapsedMilliseconds;report();}return 0;}catch{return 1;}};
  try
  {
   Check(db,sqlite3_open_v2(Z(database),out db,1|0x10000,IntPtr.Zero));Check(db,sqlite3_busy_timeout(db,10000));Exec(db,"PRAGMA query_only=ON");Exec(db,"BEGIN");sqlite3_progress_handler(db,100000,heartbeat,IntPtr.Zero);
   Console.WriteLine("正在读取已提交的数据快照。统计阶段总量未知，不显示虚假百分比。");report();
   List<Group> groups=new List<Group>();Result result=new Result();IntPtr count=Prepare(db,"SELECT result,count(*),coalesce(sum(CASE WHEN "+Valid+" THEN 1 ELSE 0 END),0) FROM results GROUP BY result ORDER BY result");
   try
   {
    int rc;while((rc=sqlite3_step(count))==100)
    {
     string name=Text(count,0);long total=sqlite3_column_int64(count,1);
     if(Array.IndexOf(Categories,name)<0){result.Excluded+=total;continue;}
     Group g=new Group();g.Name=name;g.Total=total;g.Good=sqlite3_column_int64(count,2);groups.Add(g);result.Rows+=g.Total;result.Credentials+=g.Good;
    }
    if(rc!=101)Check(db,rc);
   }
   finally{sqlite3_finalize(count);}
   groups.Sort(delegate(Group a,Group b){return Array.IndexOf(Categories,a.Name).CompareTo(Array.IndexOf(Categories,b.Name));});
   result.Incomplete=result.Rows-result.Credentials;knownRows=result.Rows;phase="正在导出";Console.WriteLine();report();
   bool zipped=groups.Count>1||result.Incomplete>0;
   string filename=zipped?stamp+"_全部结果("+result.Rows.ToString(CultureInfo.InvariantCulture)+")_账号密码.zip":groups.Count==1?Name(stamp,groups[0].Name,result.Rows):stamp+"_全部结果(0)_账号密码.txt";
   string final=Path.Combine(outputRoot,filename);if(File.Exists(final))throw new IOException("同名导出文件已存在，请稍后重试；原文件不会被覆盖。");
   Action advanced=delegate {
    processed++;if(processed%10000==0){report();if(new DriveInfo(Path.GetPathRoot(final)).AvailableFreeSpace<1024L*1024*1024)throw new IOException("磁盘剩余空间不足1GiB，已停止导出，未发布未完成文件。");}
   };
   using(FileStream file=new FileStream(part,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536))
   {
    ownPart=true;
    if(zipped)
    {
     using(FileStream anomalies=new FileStream(reject,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536))
     {
      ownRejected=true;
      using(StreamWriter invalid=new StreamWriter(anomalies,Utf8,65536,true))
      using(ZipArchive zip=new ZipArchive(file,ZipArchiveMode.Create,true,Encoding.UTF8))
      {
       invalid.Write("行号\t分类\t已保存账号\t已保存密码\t说明\r\n");
       foreach(Group g in groups)
       {
        using(StreamWriter output=Writer(zip.CreateEntry(Name(stamp,g.Name,g.Good),CompressionLevel.Optimal).Open()))WriteRows(db,g,output,invalid,advanced);
       }
       phase="正在封装压缩包";report();invalid.Flush();anomalies.Position=0;
       if(result.Incomplete>0)
       {
        using(Stream output=zip.CreateEntry("异常行清单.txt",CompressionLevel.Optimal).Open())anomalies.CopyTo(output);

       }
      }
     }
    }
    else if(groups.Count==1){using(StreamWriter output=new StreamWriter(file,Utf8,65536,true))WriteRows(db,groups[0],output,null,advanced);}
    if(processed!=result.Rows)throw new InvalidDataException("数据快照行数对账失败，未发布导出文件。");file.Flush(true);
   }
   Exec(db,"COMMIT");
   try{File.Move(part,final);ownPart=false;}catch(IOException){throw new IOException("无法发布导出文件，请检查同名文件、写入权限与磁盘空间；已有文件未被覆盖。");}
   result.ZipPath=final;phase="导出完成";report();Console.WriteLine();return result;
  }
  finally
  {
   if(db!=IntPtr.Zero){sqlite3_progress_handler(db,0,null,IntPtr.Zero);sqlite3_close(db);}GC.KeepAlive(heartbeat);
   if(ownPart&&File.Exists(part))File.Delete(part);if(ownRejected&&File.Exists(reject))File.Delete(reject);
  }
 }
}
