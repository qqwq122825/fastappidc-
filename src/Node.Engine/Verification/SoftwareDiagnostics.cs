using System.ComponentModel;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Node.Contracts;

namespace Node.Engine.Verification;

public static class SoftwareDiagnostics
{
    // Defense in depth: explicit credential values, keyed JSON/form/header/XML secrets,
    // URL userinfo/query, email addresses and opaque long authentication material.
    public static string Redact(string? value,int limit=2048,params string[] secrets)
    {
        var text=value??"";if(text.Length==0)return "";
        foreach(var secret in secrets.Where(x=>!string.IsNullOrEmpty(x)).OrderByDescending(x=>x.Length))
        {
            text=text.Replace(secret,"[REDACTED]",StringComparison.Ordinal);
            text=text.Replace(System.Net.WebUtility.HtmlEncode(secret),"[REDACTED]",StringComparison.Ordinal);
            text=text.Replace(Uri.EscapeDataString(secret),"[REDACTED]",StringComparison.OrdinalIgnoreCase);
        }
        const RegexOptions options=RegexOptions.IgnoreCase|RegexOptions.CultureInvariant;
        text=Regex.Replace(text,@"\bAuthorization\s*[:=]\s*(?:Bearer\s+|Basic\s+)?[^\s,;]+","Authorization=[REDACTED]",options,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"(https?|socks5?)://[^\s/@]+:[^\s/@]+@","$1://[REDACTED]@",options,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"\b(password|passwd|pwd|token|access_token|refresh_token|authorization|cookie|set-cookie|secret|sessionkey|session_key|scnt|adi_pb|trustToken|x-apple-id-session-id|x-apple-auth-attributes)\b[\""']?\s*[:=]\s*(?:[\""'][^\""']*[\""']|[^\s,;<>]+)","$1=[REDACTED]",options,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"(?im)\b(Authorization|Cookie|Set-Cookie)\s*:\s*[^\r\n]*", "$1: [REDACTED]",options,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"<data>.*?</data>","<data>[REDACTED]</data>",options|RegexOptions.Singleline,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"<key>\s*(password|token|cookie|secret|spd|M1|M2|A2k|sessionkey|adi_pb)\s*</key>\s*<(string|data)>.*?</\2>","<key>$1</key><string>[REDACTED]</string>",options|RegexOptions.Singleline,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"([?&][^=\s&]+)=([^&\s]+)","$1=[REDACTED]",options,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"[\w.+-]+@[\w.-]+\.[A-Za-z]{2,}","[ACCOUNT]",options,TimeSpan.FromSeconds(1));
        text=Regex.Replace(text,@"\b[A-Za-z0-9+/=_-]{64,}\b","[OPAQUE]",options,TimeSpan.FromSeconds(1));
        text=string.Concat(text.Select(c=>char.IsControl(c)?' ':c));
        if(text.Length<=limit)return text;
        var n=limit;if(n>0&&char.IsHighSurrogate(text[n-1]))n--;return text[..n];
    }
    public static bool IsTimeout(Exception error)
        =>error is TimeoutException or OperationCanceledException||error is SocketException {SocketErrorCode:SocketError.TimedOut}||
          (error is AggregateException aggregate?aggregate.InnerExceptions.Any(IsTimeout):error.InnerException is {} inner&&IsTimeout(inner));
    public static bool IsUnrecoverable(Exception error)
        =>error is IndexOutOfRangeException or NullReferenceException or AccessViolationException or InvalidProgramException or
          OutOfMemoryException or StackOverflowException or ArrayTypeMismatchException or RankException or BadImageFormatException||
          (error is AggregateException aggregate?aggregate.InnerExceptions.Any(IsUnrecoverable):error.InnerException is {} inner&&IsUnrecoverable(inner));
    public static VerificationEvidence FromException(Exception error,int? stage=null,params string[] secrets)
    {
        stage??=error is RequestStageTimeoutException timed?timed.Stage switch{"GSA/init"=>0,"GSA/complete"=>1,_=>(int?)null}:null;
        if(IsTimeout(error))return new(null,error is RequestStageTimeoutException?"STAGE_TIMEOUT":"NET_TIMEOUT",Reason:"请求超时",TimeoutDetail:error.Message){Stage=stage,IsTimeout=true};
        var nodes=new List<Exception>();var pending=new Queue<Exception>();pending.Enqueue(error);
        while(pending.Count>0&&nodes.Count<32){var node=pending.Dequeue();if(nodes.Contains(node))continue;nodes.Add(node);if(node is AggregateException aggregate){foreach(var child in aggregate.InnerExceptions)pending.Enqueue(child);}else if(node.InnerException is {} inner)pending.Enqueue(inner);}
        var http=nodes.OfType<HttpRequestException>().FirstOrDefault(x=>x.StatusCode is not null)?.StatusCode;
        var native=nodes.OfType<Win32Exception>().FirstOrDefault()?.NativeErrorCode;
        var fatal=IsUnrecoverable(error);
        var category=fatal?"Fatal":nodes.Any(x=>x is System.Security.Authentication.AuthenticationException)?"TLS":nodes.Any(x=>x is SocketException or HttpRequestException or IOException)?"Network":error is InvalidDataException or FormatException or System.Text.Json.JsonException?"Protocol":"Software";
        var chain=string.Join(" -> ",nodes.Select(x=>$"{Redact(x.GetType().FullName,128)}(HResult={x.HResult}"+(x is Win32Exception nativeError?$";NativeErrorCode={nativeError.NativeErrorCode}":"")+$"): {Redact(x.Message,256,secrets)}"))+(pending.Count>0?" -> [chain truncated]":"");
        var evidence=new VerificationEvidence(http is null?null:(int)http,(fatal?"FATAL_":"SOFTWARE_")+category.ToUpperInvariant(),Reason:Redact(error.Message,512,secrets)){Stage=stage};
        return fatal?evidence with{SoftwareError=new(){Category="Fatal",ErrorType=error.GetType().FullName??error.GetType().Name,HResult=error.HResult,NativeErrorCode=native,ExceptionChain=Redact(chain,16384,secrets),Reason=Redact(error.Message,512,secrets),RawError=Redact(error.Message,2048,secrets),RawErrorTruncated=error.Message.Length>2048}}:evidence;
    }
    public static VerificationEvidence? Final(AccountVerificationResult result)
    {
        var evidence=result.Evidence;
        if(evidence?.IsTimeout==true||evidence?.BusinessCode is "NET_TIMEOUT" or "STAGE_TIMEOUT")return evidence;
        if(evidence?.SoftwareError is not null)return evidence;
        // Explicit business verdicts, including password rejection/2FA, are NOT software errors.
        if(result.Outcome is not (AccountOutcome.Other or AccountOutcome.Timeout))return evidence;
        if(evidence?.IsSimulated==true)return evidence;
        return evidence??new VerificationEvidence(Reason:"验证未完成，未获得明确业务结果。");
    }
    public static VerificationEvidence Sanitize(VerificationEvidence evidence,params string[] secrets)
    {
        var error=evidence.SoftwareError;
        return evidence with{BusinessCode=Redact(evidence.BusinessCode,256,secrets),Reason=Redact(evidence.Reason,1024,secrets),TimeoutDetail=Redact(evidence.TimeoutDetail,1024,secrets),Hsc=evidence.Hsc is null?null:Redact(evidence.Hsc,96,secrets),Au=evidence.Au is null?null:Redact(evidence.Au,96,secrets),SpdDiagnostic=Redact(evidence.SpdDiagnostic,1024,secrets),SoftwareError=error is null?null:error with{Category=Redact(error.Category,64,secrets),ErrorType=Redact(error.ErrorType,256,secrets),Reason=Redact(error.Reason,512,secrets),ExceptionChain=Redact(error.ExceptionChain,16384,secrets),RawError=Redact(error.RawError,2048,secrets),RawErrorTruncated=error.RawErrorTruncated||error.RawError.Length>2048}};
    }
}
