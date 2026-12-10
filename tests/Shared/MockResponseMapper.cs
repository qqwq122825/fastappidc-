using Node.Engine;
namespace Node.Engine.Verification;

/// <summary>Demonstration codes only, NOT observations of an account server.</summary>
public static class MockResponseMapper
{
    private static readonly VerificationEvidence[] Values=
    [
        new(200,"MOCK_PASSWORD_CORRECT","未执行","密码正确（模拟）","",true),
        new(401,"MOCK_PASSWORD_INCORRECT","未执行","密码错误（模拟）","",true),
        new(403,"MOCK_NOT_ACTIVATED","未执行","未激活（模拟）","",true),
        new(423,"MOCK_LOCKED","未执行","锁定（模拟）","",true),
        new(202,"MOCK_TWO_FACTOR","未执行","需要二次验证（模拟）","",true),
        new(404,"MOCK_NOT_EXISTS","未执行","账号不存在（模拟）","",true),
        new(null,"MOCK_TIMEOUT","未执行","模拟验证超时","模拟验证等待超时（未发送HTTP）",true),
        new(500,"MOCK_OTHER","未执行","其他结果（模拟）","",true)
    ];
    public static VerificationEvidence For(AccountOutcome outcome)=>Values[(int)outcome];
}
