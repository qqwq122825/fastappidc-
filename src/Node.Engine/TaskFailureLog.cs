using System.Text;
using Node.Contracts;
using Node.Engine.Verification;
namespace Node.Engine;

// Terminal task errors are independent of debug mode and SQLite availability.
// The existing 16-column errors.txt format remains readable by old tooling.
internal static class TaskFailureLog
{
    internal const string Header="UTC\tTaskId\tLineNumber\tStage\tCategory\tHTTP\tEC\tHSC\tAU\tErrorType\tHResult\tNativeErrorCode\tExceptionChain\tReason\tRawError\tRawErrorTruncated\n";
    internal static (VerificationEvidence Evidence,SoftwareError Failure) Build(Exception error,string origin)
    {
        var evidence=SoftwareDiagnostics.Sanitize(SoftwareDiagnostics.FromException(error));
        var detail=error.ToString();
        var failure=new SoftwareError{Category="TaskFailure/"+SoftwareDiagnostics.Redact(origin,48),ErrorType=error.GetType().FullName??error.GetType().Name,HResult=error.HResult,
            NativeErrorCode=error is Microsoft.Data.Sqlite.SqliteException sqlite?sqlite.SqliteExtendedErrorCode:evidence.SoftwareError?.NativeErrorCode,
            ExceptionChain=SoftwareDiagnostics.Redact(detail,16384),Reason=SoftwareDiagnostics.Redact(error.Message,1024),RawError=SoftwareDiagnostics.Redact(detail,4096),RawErrorTruncated=detail.Length>4096};
        return(evidence,failure);
    }
    internal static void Append(string folder,string task,Exception error,string origin)
    {
        var(evidence,failure)=Build(error,origin);
        using var stream=new FileStream(Path.Combine(folder,"errors.txt"),FileMode.OpenOrCreate,FileAccess.Write,FileShare.Read);
        stream.Position=stream.Length;if(stream.Length==0)stream.Write(Encoding.UTF8.GetBytes(Header));
        var cells=new object?[]{DateTimeOffset.UtcNow.ToString("O"),task,0,SqliteResultStore.Stage(evidence.Stage),failure.Category,evidence.HttpStatus,evidence.Ec,evidence.Hsc,evidence.Au,failure.ErrorType,failure.HResult,failure.NativeErrorCode,failure.ExceptionChain,failure.Reason,failure.RawError,failure.RawErrorTruncated};
        var row=string.Join('\t',cells.Select(x=>string.Concat((x?.ToString()??"").Select(c=>char.IsControl(c)?' ':c))))+"\n";
        stream.Write(Encoding.UTF8.GetBytes(row));stream.Flush(true);
    }
}
