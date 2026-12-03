using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Node.Engine.Apple;
using Node.Engine.Verification;

internal static class AppleProtocolTests
{
    public static IEnumerable<(string Name, Func<Task> Run)> Cases()
    {
        yield return ("Apple TCP/SOCKS connect timeout is capped at10s without changing request-stage budgets", () =>
        {
            Check(AppleHttp.ConnectTimeout(TimeSpan.FromSeconds(30))==TimeSpan.FromSeconds(10),"30s transport connect was not capped");
            Check(AppleHttp.ConnectTimeout(TimeSpan.FromSeconds(4))==TimeSpan.FromSeconds(4),"shorter configured connect timeout changed");
            Check(new RequestStageRunner(TimeSpan.FromSeconds(20)).Timeout==TimeSpan.FromSeconds(20),"request-stage budget was incorrectly capped");
            return Task.CompletedTask;
        });
        yield return ("XML plist round-trips data/array/dict and binary plist parses", () =>
        {
            var source = new PlDict()
                .Add("Header", new PlDict().Add("Version", new PlString("1.0.1")))
                .Add("Request", new PlDict()
                    .Add("u", new PlString("a@example.test"))
                    .Add("A2k", new PlData(Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()))
                    .Add("ps", new PlArray([new PlString("s2k"), new PlString("s2k_fo")]))
                    .Add("o", new PlString("init")));
            var root = Plist.Parse(Plist.WriteXml(source)) as PlDict;
            Check(root is not null, "dict root");
            var fields = root!.Dict("Request");
            Check(fields is not null, "nested dict");
            Check(fields!.Str("u") == "a@example.test", "string value");
            Check(fields.Data("A2k") is { Length: 32 } data && data[31] == 31, "data value");
            Check(fields.Arr("ps") is { Items.Count: 2 }, "array length");

            var binaryRoot = Plist.Parse(BuildBinaryPlist()) as PlDict;
            Check(binaryRoot is not null && binaryRoot.Int("k") == 7, "binary plist integer");
            return Task.CompletedTask;
        });

        yield return ("Apple SRP proof matches an independent server for s2k and s2k_fo", () =>
        {
            foreach (var protocol in new[] { AppleSrpClient.ProtocolS2k, AppleSrpClient.ProtocolS2kFo })
            foreach (var padded in new[] { false, true })
            {
                const string account = "person@example.test";
                const string password = "Secret-Pass-1";
                var salt = RandomNumberGenerator.GetBytes(16);
                const int iterations = 1000;
                var client = new AppleSrpClient(account, password, padded, RandomNumberGenerator.GetBytes(32));
                var serverSecret = AppleSrpClient.ParseUnsigned(RandomNumberGenerator.GetBytes(32));
                var verifier = AppleSrpClient.Verifier(password, salt, iterations, protocol);
                var serverPublic = AppleSrpClient.ServerPublicKey(verifier, serverSecret);
                var m1 = client.ComputeProof(salt, serverPublic, iterations, protocol);
                var (expectedM1, expectedM2) = AppleSrpClient.ServerProofs(Encoding.UTF8.GetBytes(account), salt, client.PublicKey, serverPublic, verifier, serverSecret);
                Check(m1.SequenceEqual(expectedM1), $"M1 mismatch ({protocol}, padded={padded})");
                Check(client.VerifyServerProof(expectedM2), "client accepts server M2");
                Check(!client.VerifyServerProof(new byte[32]), "client rejects a wrong M2");
                var expectedK = AppleSrpClient.ParseUnsigned(SHA256.HashData(AppleSrpClient.Concat(
                    AppleSrpClient.ToMinimal(AppleSrpClient.GroupPrime), AppleSrpClient.Pad(AppleSrpClient.GroupGenerator))));
                Check(AppleSrpClient.Multiplier == expectedK, "SRP k multiplier is H(N||G)");
            }
            return Task.CompletedTask;
        });

        yield return ("Verified SPD decrypts session/S-minimal/S-padded variants and applies latest rules", () =>
        {
            var session=RandomNumberGenerator.GetBytes(32);
            var shared=RandomNumberGenerator.GetBytes(31);
            var padded=new byte[AppleSrpClient.PublicKeyBytes];shared.CopyTo(padded.AsSpan(padded.Length-shared.Length));
            var ut1=AppleSpdInspector.Inspect(EncryptSpd(new PlDict().Add("ut",new PlInt(1)).Add("authmode",new PlInt(1)),session),session,shared,"repair");
            Check(ut1 is {Decrypted:true,Resolved:true,Outcome:AccountOutcome.PasswordCorrect,Code:"SPD_UT1"},"ut1/session-key classification");
            var ut2=AppleSpdInspector.Inspect(EncryptSpd(new PlDict().Add("ut",new PlInt(2)).Add("authmode",new PlInt(1)),shared),session,shared,"repair");
            Check(ut2 is {Decrypted:true,Resolved:true,Outcome:AccountOutcome.PasswordCorrect,Code:"SPD_UT2"},"ut2/S-minimal classification");
            var phones=new PlArray([new PlDict().Add("type",new PlString("2fa"))]);
            var ut4Body=new PlDict().Add("ut",new PlInt(4)).Add("authmode",new PlInt(1)).Add("additionalInfo",new PlDict().Add("phoneNumbers",phones));
            var ut4=AppleSpdInspector.Inspect(EncryptSpd(ut4Body,padded),session,shared,"secondaryAuth");
            Check(ut4 is {Decrypted:true,Resolved:true,HasTwoFactorPhone:true,AccountTwoFactorStatus:"enabled",Outcome:AccountOutcome.TwoFactor,Code:"SPD_UT4_2FA"},"ut4/S-padded 2FA classification");
            var enabled=AppleSpdInspector.Inspect(EncryptSpd(ut4Body,session),session,shared,null);
            Check(enabled is {Decrypted:true,Resolved:true,AccountTwoFactorStatus:"enabled",Outcome:null,Code:"SPD_UT4_2FA_ENABLED"},"ut4 without current challenge records enabled state without overriding verdict");
            var unresolved=AppleSpdInspector.Inspect(EncryptSpd(new PlDict().Add("ut",new PlInt(1)).Add("authmode",new PlInt(2)),session),session,shared,"repair");
            Check(unresolved is {Decrypted:true,Resolved:false,Outcome:null,Code:"SPD_UNRESOLVED"},"wrong authmode remains unresolved");
            var invalid=AppleSpdInspector.Inspect(new byte[15],session,shared,"repair");
            Check(invalid is {Decrypted:false,Resolved:false,Code:"SPD_INVALID"},"invalid ciphertext remains unresolved");
            return Task.CompletedTask;
        });

        yield return ("Windows x64 SRP uses GMP and matches managed modular exponentiation", () =>
        {
            var modulus = AppleSrpClient.GroupPrime;
            var exponent = AppleSrpClient.ParseUnsigned(RandomNumberGenerator.GetBytes(256));
            if (exponent.IsZero) exponent = BigInteger.One;
            var expected = BigInteger.ModPow(new BigInteger(2), exponent, modulus);
            var actual = SrpModularArithmetic.ModPow(new BigInteger(2), exponent, modulus);
            Check(actual == expected, "GMP and managed results differ");
            if (OperatingSystem.IsWindows() && Environment.Is64BitProcess && Environment.GetEnvironmentVariable("NODE_SRP_DISABLE_GMP") != "1")
                Check(SrpModularArithmetic.NativeAvailable && SrpModularArithmetic.BackendName.StartsWith("GMP 6.3", StringComparison.Ordinal), "Windows x64 native backend was not loaded: " + SrpModularArithmetic.FallbackReason);
            return Task.CompletedTask;
        });

        yield return ("Apple verdict table maps only explicit Apple answers", () =>
        {
            Check(AppleVerdict.Classify(0, "").Outcome == AccountOutcome.PasswordCorrect, "ec=0 valid");
            Check(AppleVerdict.Classify(-20101, "Enter the correct password for this Apple Account").Outcome == AccountOutcome.PasswordIncorrect, "wrong password");
            Check(AppleVerdict.Classify(-20101, "This Apple Account has been locked for security reasons").Code == AppleVerdict.SecurityLock, "security lock separated");
            Check(AppleVerdict.Classify(-1, "Account is disabled").Outcome == AccountOutcome.Locked, "locked");
            Check(AppleVerdict.Classify(-1, "This Apple Account is not active").Outcome == AccountOutcome.NotActivated, "not active");
            Check(AppleVerdict.Classify(-1, "The account does not exist").Outcome == AccountOutcome.NotExists, "not exists");
            Check(AppleVerdict.Classify(-22421, "An unknown error occurred").Outcome == AccountOutcome.Other, "unknown stays other");
            Check(AppleVerdict.FromTransport(new HttpRequestException("x", null, HttpStatusCode.ServiceUnavailable)).Outcome == AccountOutcome.Timeout, "503 is not a password verdict");
            Check(AppleVerdict.FromTransport(new SocketException((int)SocketError.ConnectionRefused)).Outcome == AccountOutcome.Timeout, "proxy/network failures require IP replacement, never an account verdict");
            return Task.CompletedTask;
        });

        yield return ("New Apple identities use macOS14.4.1 and MacBook-only coherent profiles", () =>
        {
            var allowed=new HashSet<string>(StringComparer.Ordinal){"MacBookPro15,1","MacBookPro16,1"};
            for(var i=0;i<100;i++)
            {
                var profile=AppleDeviceProfile.Create();
                Check(allowed.Contains(profile.Model),"non-MacBook model "+profile.Model);
                Check(profile.ClientInfo==$"<{profile.Model}> <Mac OS X;14.4.1;23E224> <com.apple.AuthKit/1 (com.apple.akd/1.0)>","client info mismatch");
                Check(profile.UserAgent=="akd/1.0 CFNetwork/1494.0.7 Darwin/23.4.0","user agent mismatch");
                Check(AppleDeviceProfile.OperatingSystemVersion=="macOS 14.4.1 (23E224)","display version mismatch");
            }
            var existing=new AppleDeviceProfile("iMac17,1","<iMac17,1> <Mac OS X;10.13.6;17G65> <com.apple.AuthKit/1 (com.apple.akd/1.0)>","akd/1.0 CFNetwork/902.2 Darwin/17.7.0");
            var parsed=AppleDeviceProfile.Parse(JsonSerializer.Serialize(existing));
            Check(parsed==existing,"existing provisioned identity was rewritten");
            return Task.CompletedTask;
        });

        yield return ("Device public headers reuse exactly15 times then refresh bound route", async () =>
        {
            var root=Path.Combine(Path.GetTempPath(),"apple-header-reuse-"+Guid.NewGuid().ToString("N"));
            var settings=new AppleVerificationSettings{DeviceDirectory=root,AnisetteOrigins=["http://127.0.0.1:1"],ExtraCaPem=null,HeaderLifetime=TimeSpan.FromHours(1)};
            var anisette=new AppleAnisetteClient(settings);
            var profile=AppleDeviceProfile.Create();
            var cached=new ApplePublicHeaders("md","mdm","17106176","lu","device",profile.ClientInfo,profile.UserAgent,"en_US","US");
            var context=new AppleDeviceContext("slot-0",profile,cached,System.Diagnostics.Stopwatch.GetTimestamp(),"127.0.0.1:1080",true,15);
            for(var i=1;i<=15;i++)Check(ReferenceEquals(cached,await context.GetAsync(anisette,settings.HeaderLifetime,CancellationToken.None)),"cached use "+i);
            Check(context.Uses==15&&context.PublicHeadersThroughProxy&&context.ProxyAddress=="127.0.0.1:1080","route/count bound to device");
            var refreshed=false;try{await context.GetAsync(anisette,settings.HeaderLifetime,CancellationToken.None);}
            catch{refreshed=true;}Check(refreshed,"16th use refreshes instead of returning the cached header");
            try{Directory.Delete(root,true);}catch{}
        });

        yield return ("GSA verifier: ec=0 + M2 => password correct over real HTTP", async () =>
        {
            await using var stub = new GsaStub("correct", null);
            var result = await VerifyGsaAsync(stub);
            Check(result.Outcome == AccountOutcome.PasswordCorrect, "outcome " + result.Outcome);
            Check(result.Evidence is { HttpStatus: 200, BusinessCode: "EC:0", IsSimulated: false }, "evidence " + result.Evidence);
            Check(result.SrpComputeMicroseconds > 0, "per-account SRP compute time is measured independently from HTTP");
            Check(stub.Calls == 2, "two GSA posts, calls=" + stub.Calls);
        });

        yield return ("GSA verifier: au=repair returns structured trigger for web review", async () =>
        {
            await using var stub = new GsaStub("correct", "repair");
            var result = await VerifyGsaAsync(stub);
            Check(result.Outcome == AccountOutcome.TwoFactor && result.Au == "repair", "two-factor trigger");
            Check(WebReviewCoordinator.Required(result), "coordinator accepts the trigger");
            Check(result.Evidence!.BusinessCode == "AU:repair", "business code");
        });

        yield return ("GSA verifier: Apple password rejection is an explicit wrong password", async () =>
        {
            await using var stub = new GsaStub("wrong", null);
            var result = await VerifyGsaAsync(stub);
            Check(result.Outcome == AccountOutcome.PasswordIncorrect && result.Evidence!.BusinessCode.StartsWith("EC:"), "wrong password classification");
        });

        yield return ("GSA verifier: missing server proof is never a password success", async () =>
        {
            await using var stub = new GsaStub("noproof", null);
            var result = await VerifyGsaAsync(stub);
            Check(result.Outcome == AccountOutcome.Other && result.Evidence!.BusinessCode == "NO_M2", "no fabricated success");
        });

        yield return ("GSA verifier: HTTP 503 is a retryable timeout, not a business verdict", async () =>
        {
            await using var stub = new GsaStub("unavailable", null);
            var result = await VerifyGsaAsync(stub);
            Check(result.Outcome == AccountOutcome.Timeout && result.Evidence is { BusinessCode: "NET_SERVER", HttpStatus: 503 } && result.Recovery==RecoveryAction.ReplaceIpAndDevice, "503 explicitly replaces both IP and device");
        });

        yield return ("IDMSA review: sa proves the password across a separate cookie session", async () =>
        {
            await using var stub = new IdmsaStub("sa");
            var verifier = new AppleIdmsaVerifier(IdmsaSettings(stub.Prefix));
            var result = await verifier.ReviewAsync(new WebReviewRequest(await CredentialRecordAsync(), "", new RequestStageRunner(TimeSpan.FromSeconds(10)), Primary("repair")), default);
            Check(result.Outcome == WebReviewOutcome.Reviewed && result.Verdict == AccountOutcome.PasswordCorrect, "explicit proof " + result.Reason);
            Check(stub.InitCalls == 1 && stub.CompleteCalls == 1, "init + complete");
            Check(stub.SawSessionHeader, "scnt session header replayed");
        });

        yield return ("IDMSA review: hsa2 asks for a code and never claims success", async () =>
        {
            await using var stub = new IdmsaStub("hsa2");
            var verifier = new AppleIdmsaVerifier(IdmsaSettings(stub.Prefix));
            var result = await verifier.ReviewAsync(new WebReviewRequest(await CredentialRecordAsync(), "", new RequestStageRunner(TimeSpan.FromSeconds(10)), Primary("secondaryAuth")), default);
            Check(result.Outcome == WebReviewOutcome.RequiresUserAction && result.Verdict is null, "needs user action");
        });

        yield return ("IDMSA review: explicit ec=-20101 is an Apple password rejection", async () =>
        {
            await using var stub = new IdmsaStub("rejected");
            var verifier = new AppleIdmsaVerifier(IdmsaSettings(stub.Prefix));
            var result = await verifier.ReviewAsync(new WebReviewRequest(await CredentialRecordAsync(), "", new RequestStageRunner(TimeSpan.FromSeconds(10)), Primary("repair")), default);
            Check(result.Verdict == AccountOutcome.PasswordIncorrect, "wrong password adopted: " + result.Outcome + "/" + result.Verdict + "/" + result.Reason);
        });

        yield return ("Coordinator keeps TwoFactor unless the review carries an explicit verdict", async () =>
        {
            var annotated = await new WebReviewCoordinator(new FixedReviewer(new WebReviewResult(WebReviewOutcome.Reviewed, "已复核"))).ReviewAsync(
                new WebReviewRequest(new("DOES_NOT_EXIST", 1, 0, 1), "", new RequestStageRunner(TimeSpan.FromSeconds(5)), Primary("repair")), default);
            Check(annotated.Outcome == AccountOutcome.TwoFactor, "annotation only");
            var proven = await new WebReviewCoordinator(new FixedReviewer(new WebReviewResult(WebReviewOutcome.Reviewed, "密码验证通过。", false, AccountOutcome.PasswordCorrect))).ReviewAsync(
                new WebReviewRequest(new("DOES_NOT_EXIST", 1, 0, 1), "", new RequestStageRunner(TimeSpan.FromSeconds(5)), Primary("repair")), default);
            Check(proven.Outcome == AccountOutcome.PasswordCorrect && proven.Evidence!.WebReview == "已复核", "explicit verdict applied");
        });
    }

    private static AccountVerificationResult Primary(string au) => new(AccountOutcome.TwoFactor, Evidence: new(200, "AU:" + au, "未执行", "需要二次验证"), Au: au);

    private static AppleVerificationSettings IdmsaSettings(string prefix) => new()
    {
        AnisetteOrigins = ["http://127.0.0.1:1"],
        DeviceDirectory = Path.Combine(Path.GetTempPath(), "apple-idmsa-" + Guid.NewGuid().ToString("N")),
        IdmsaInit = new Uri(prefix + "init"),
        IdmsaComplete = new Uri(prefix + "complete")
    };

    private static async Task<AccountRecord> CredentialRecordAsync()
    {
        var path = Path.Combine(Path.GetTempPath(), "apple-account-" + Guid.NewGuid().ToString("N") + ".txt");
        var line = "person@example.test----Secret-Pass-1";
        await File.WriteAllTextAsync(path, line);
        return new AccountRecord(path, 1, 0, Encoding.UTF8.GetByteCount(line));
    }

    private static async Task<AccountVerificationResult> VerifyGsaAsync(GsaStub stub)
    {
        var settings = new AppleVerificationSettings
        {
            AnisetteOrigins = ["http://127.0.0.1:1"],
            DeviceDirectory = Path.Combine(Path.GetTempPath(), "apple-gsa-" + Guid.NewGuid().ToString("N")),
            GsaEndpoint = new Uri(stub.Prefix + "gsa")
        };
        var verifier = new AppleGsaVerifier(settings, new FixedHeaders());
        var record = await CredentialRecordAsync();
        return await verifier.VerifyAsync(new AccountVerificationRequest(record, null, "", 0, 0, 0, new RequestStageRunner(TimeSpan.FromSeconds(10))), default);
    }

    private static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }

    private static byte[] EncryptSpd(PlDict value, byte[] material)
    {
        using var keyHmac=new HMACSHA256(material);using var ivHmac=new HMACSHA256(material);
        var key=keyHmac.ComputeHash(Encoding.ASCII.GetBytes("extra data key:"));
        var iv=ivHmac.ComputeHash(Encoding.ASCII.GetBytes("extra data iv:"))[..16];
        using var aes=Aes.Create();aes.KeySize=256;aes.BlockSize=128;aes.Mode=CipherMode.CBC;aes.Padding=PaddingMode.PKCS7;aes.Key=key;aes.IV=iv;
        using var encryptor=aes.CreateEncryptor();var clear=Plist.WriteXml(value);return encryptor.TransformFinalBlock(clear,0,clear.Length);
    }

    private static byte[] BuildBinaryPlist()
    {
        // bplist00: one dict {"k": 7}; one object per offset-table entry.
        var objects = new List<byte[]>
        {
            new byte[] { 0xD1, 0x01, 0x02 },   // dict(1): key ref 1, value ref 2
            new byte[] { 0x51, (byte)'k' },     // ascii string "k"
            new byte[] { 0x10, 0x07 }           // int8 7
        };
        using var body = new MemoryStream();
        using var writer = new BinaryWriter(body);
        writer.Write("bplist00"u8.ToArray());
        var offsets = new List<int>();
        foreach (var item in objects) { offsets.Add((int)body.Position); writer.Write(item); }
        var tableOffset = (int)body.Position;
        foreach (var offset in offsets) writer.Write((byte)offset);
        writer.Write(new byte[6]);      // unused
        writer.Write((byte)1);          // offset width
        writer.Write((byte)1);          // ref width
        writer.Write(BigEndian(objects.Count));
        writer.Write(BigEndian(0));
        writer.Write(BigEndian(tableOffset));
        return body.ToArray();
    }

    private static byte[] BigEndian(long value)
    {
        var bytes = new byte[8];
        for (var i = 0; i < 8; i++) bytes[7 - i] = (byte)(value >> (i * 8));
        return bytes;
    }
    private sealed class FixedHeaders : IAppleHeadersSource
    {
        public Task<ApplePublicHeaders> GetAsync(RegisteredDevice? device, CancellationToken token)
            => Task.FromResult(new ApplePublicHeaders("md", "mdm", "17106176", "lu", "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE",
                "<MacBookPro15,1> <Mac OS X;14.4.1;23E224> <com.apple.AuthKit/1 (com.apple.akd/1.0)>",
                "akd/1.0 CFNetwork/1494.0.7 Darwin/23.4.0", "en_US", "US"));
    }

    private sealed class FixedReviewer(WebReviewResult result) : IWebReviewVerifier
    {
        public Task<WebReviewResult> ReviewAsync(WebReviewRequest request, CancellationToken token) => Task.FromResult(result);
    }

    /// <summary>Loopback GSA: proves request building, plist parsing, SRP and verdict mapping.</summary>
    private sealed class GsaStub : IAsyncDisposable
    {
        private const int Iterations = 1000;
        private const string Password = "Secret-Pass-1";
        private readonly StubServer server;
        private readonly string mode;
        private readonly string? au;
        private readonly byte[] salt = RandomNumberGenerator.GetBytes(16);
        private readonly BigInteger serverSecret = AppleSrpClient.ParseUnsigned(RandomNumberGenerator.GetBytes(32));
        private readonly byte[] serverPublic;
        private byte[]? clientKey;

        public GsaStub(string mode, string? au)
        {
            this.mode = mode;
            this.au = au;
            var verifier = AppleSrpClient.Verifier(Password, salt, Iterations, AppleSrpClient.ProtocolS2k);
            serverPublic = AppleSrpClient.ServerPublicKey(verifier, serverSecret);
            server = new StubServer(HandleAsync);
        }

        public string Prefix => server.Prefix;
        public int Calls => server.Calls;

        private Task<(int Status, Dictionary<string, string> Headers, string ContentType, byte[] Body)> HandleAsync(StubRequest incoming, byte[] body)
        {
            if (mode == "unavailable") return Task.FromResult((503, new Dictionary<string, string>(), "text/plain", Array.Empty<byte>()));
            var root = (PlDict)Plist.Parse(body);
            var fields = root.Dict("Request")!;
            var response = new PlDict();
            if (fields.Str("o") == "init")
            {
                response.Add("Status", new PlDict().Add("ec", new PlInt(0)));
                response.Add("s", new PlData(salt));
                response.Add("B", new PlData(serverPublic));
                response.Add("i", new PlInt(Iterations));
                response.Add("sp", new PlString(AppleSrpClient.ProtocolS2k));
                clientKey = fields.Data("A2k");
                response.Add("c", new PlString("challenge-123"));
            }
            else
            {
                var clientPublic = clientKey!;
                var verifier = AppleSrpClient.Verifier(Password, salt, Iterations, AppleSrpClient.ProtocolS2k);
                var (expectedM1, expectedM2) = AppleSrpClient.ServerProofs(Encoding.UTF8.GetBytes("person@example.test"), salt, clientPublic, serverPublic, verifier, serverSecret);
                var providedM1 = fields.Data("M1")!;
                if (mode == "wrong" || !providedM1.SequenceEqual(expectedM1))
                {
                    response.Add("Status", new PlDict().Add("ec", new PlInt(-20101)).Add("em", new PlString("Enter the correct password for this Apple Account")));
                }
                else
                {
                    var status = new PlDict().Add("ec", new PlInt(0));
                    if (au is not null) status.Add("au", new PlString(au));
                    response.Add("Status", status);
                    response.Add("M2", new PlData(mode == "noproof" ? new byte[32] : expectedM2));
                }
            }
            var document = new PlDict().Add("Response", response);
            return Task.FromResult((200, new Dictionary<string, string>(), "text/x-xml-plist", Plist.WriteXml(document)));
        }

        public ValueTask DisposeAsync() => server.DisposeAsync();
    }

    /// <summary>Loopback IDMSA: verifies the web SRP exchange, session header replay and authType mapping.</summary>
    private sealed class IdmsaStub : IAsyncDisposable
    {
        private const int Iterations = 1000;
        private const string Password = "Secret-Pass-1";
        private readonly StubServer server;
        private readonly string mode;
        private readonly byte[] salt = RandomNumberGenerator.GetBytes(16);
        private readonly BigInteger serverSecret = AppleSrpClient.ParseUnsigned(RandomNumberGenerator.GetBytes(32));
        private readonly byte[] serverPublic;
        private byte[]? clientKey;

        public IdmsaStub(string mode)
        {
            this.mode = mode;
            var verifier = AppleSrpClient.Verifier(Password, salt, Iterations, AppleSrpClient.ProtocolS2k);
            serverPublic = AppleSrpClient.ServerPublicKey(verifier, serverSecret);
            server = new StubServer(HandleAsync);
        }

        public string Prefix => server.Prefix;
        public int InitCalls;
        public int CompleteCalls;
        public bool SawSessionHeader;

        private Task<(int Status, Dictionary<string, string> Headers, string ContentType, byte[] Body)> HandleAsync(StubRequest incoming, byte[] body)
        {
            using var request = JsonDocument.Parse(body);
            var payload = request.RootElement;
            if (!payload.TryGetProperty("m1", out _)) clientKey = Convert.FromBase64String(payload.GetProperty("a").GetString()!);
            var clientPublic = clientKey!;
            var headers = new Dictionary<string, string>();
            if (payload.TryGetProperty("m1", out _))
            {
                CompleteCalls++;
                SawSessionHeader = incoming.Headers.ContainsKey("scnt");
                var verifier = AppleSrpClient.Verifier(Password, salt, Iterations, AppleSrpClient.ProtocolS2k);
                var (expectedM1, _) = AppleSrpClient.ServerProofs(Encoding.UTF8.GetBytes("person@example.test"), salt, clientPublic, serverPublic, verifier, serverSecret);
                var providedM1 = Convert.FromBase64String(payload.GetProperty("m1").GetString()!);
                if (mode == "rejected" || !providedM1.SequenceEqual(expectedM1))
                    return Task.FromResult((409, headers, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { serviceErrors = new[] { new { code = -20101, message = "Enter the correct password for this Apple Account" } } })));
                var answer = mode == "hsa2" ? new { authType = "hsa2" } : new { authType = "sa" };
                return Task.FromResult((200, headers, "application/json", JsonSerializer.SerializeToUtf8Bytes(answer)));
            }
            InitCalls++;
            headers["scnt"] = "session-token-fixture";
            headers["X-Apple-ID-Session-Id"] = "id-session-fixture";
            var challenge = new
            {
                salt = Convert.ToBase64String(salt),
                b = Convert.ToBase64String(serverPublic),
                c = "challenge-123",
                iteration = Iterations,
                protocol = AppleSrpClient.ProtocolS2k
            };
            return Task.FromResult((200, headers, "application/json", JsonSerializer.SerializeToUtf8Bytes(challenge)));
        }

        public ValueTask DisposeAsync() => server.DisposeAsync();
    }

    private sealed record StubRequest(Dictionary<string, string> Headers);

    private sealed class StubServer : IAsyncDisposable
    {
        private readonly HttpListener listener = new();
        private readonly CancellationTokenSource stop = new();
        private readonly Task loop;
        private int calls;

        public StubServer(Func<StubRequest, byte[], Task<(int Status, Dictionary<string, string> Headers, string ContentType, byte[] Body)>> handler)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
            Prefix = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(Prefix);
            listener.Start();
            loop = Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); }
                    catch (Exception) { return; }
                    try
                    {
                        using var memory = new MemoryStream();
                        await context.Request.InputStream.CopyToAsync(memory);
                        Interlocked.Increment(ref calls);
                        var incoming = new StubRequest(context.Request.Headers.AllKeys
                            .Where(key => key is not null)
                            .ToDictionary(key => key!, key => context.Request.Headers[key] ?? ""));
                        var (status, headers, contentType, body) = await handler(incoming, memory.ToArray());
                        context.Response.StatusCode = status;
                        context.Response.ContentType = contentType;
                        foreach (var pair in headers) context.Response.Headers[pair.Key] = pair.Value;
                        if (body.Length > 0) await context.Response.OutputStream.WriteAsync(body);
                        context.Response.Close();
                    }
                    catch (Exception)
                    {
                        try { context.Response.Abort(); } catch (ObjectDisposedException) { }
                    }
                }
            });
        }

        public string Prefix { get; }
        public int Calls => Volatile.Read(ref calls);

        public ValueTask DisposeAsync()
        {
            stop.Cancel();
            try { listener.Stop(); listener.Close(); } catch (ObjectDisposedException) { }
            return ValueTask.CompletedTask;
        }
    }
}
