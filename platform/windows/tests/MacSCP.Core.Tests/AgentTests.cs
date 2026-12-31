using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text;
using MacSCP.Core.Sftp;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Crypto.Utilities;

namespace MacSCP.Core.Tests;

/// <summary>
/// Agent login against a small agent of our own on a private pipe. The real Windows agent is never touched,
/// because adding a test key to it would change the user's own setup.
/// </summary>
public sealed class AgentTests(TestServer server) : IClassFixture<TestServer>
{
    [Fact]
    public async Task Logs_in_with_the_key_the_agent_holds_and_explains_an_empty_agent()
    {
        var before = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
        try
        {
            using (var agent = new FakeAgent(TestServer.Key("id_ed25519")))
            {
                Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", agent.Address);
                await using var s = new SftpSession(server.Settings(new Authentication.Agent()));
                await s.ConnectAsync();
                Assert.Equal("/home/tester", await s.RealPathAsync("."));
                Assert.Equal(1, agent.Signatures);
            }
            using (var empty = new FakeAgent(null))
            {
                Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", empty.Address);
                await using var s = new SftpSession(server.Settings(new Authentication.Agent()));
                Assert.Contains("ssh-add", (await Expect.Error(ErrorKind.AuthenticationFailed, () => s.ConnectAsync())).Message);
            }
        }
        finally { Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", before); }
    }

    private sealed class FakeAgent : IDisposable
    {
        private readonly string _name = "macscp-test-agent-" + Guid.NewGuid().ToString("N");
        private readonly CancellationTokenSource _stop = new();
        private readonly Ed25519PrivateKeyParameters? _key;
        public string Address => @"\\.\pipe\" + _name;
        public int Signatures { get; private set; }

        public FakeAgent(string? keyFile)
        {
            if (keyFile is not null)
            {
                var lines = File.ReadAllLines(keyFile).Where(l => !l.StartsWith("-----"));
                _key = (Ed25519PrivateKeyParameters)OpenSshPrivateKeyUtilities.ParsePrivateKeyBlob(Convert.FromBase64String(string.Concat(lines)));
            }
            _ = ServeAsync();
        }

        private static byte[] Text(byte[] b) { var r = new byte[4 + b.Length]; BinaryPrimitives.WriteInt32BigEndian(r, b.Length); b.CopyTo(r, 4); return r; }
        private static byte[] Text(string s) => Text(Encoding.ASCII.GetBytes(s));

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    await using var pipe = new NamedPipeServerStream(_name, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    await pipe.WaitForConnectionAsync(_stop.Token);
                    try
                    {
                        var length = new byte[4];
                        while (true)
                        {
                            await pipe.ReadExactlyAsync(length, _stop.Token);
                            var request = new byte[BinaryPrimitives.ReadInt32BigEndian(length)];
                            await pipe.ReadExactlyAsync(request, _stop.Token);
                            await pipe.WriteAsync(Text(Answer(request)), _stop.Token);
                        }
                    }
                    catch (IOException) { }
                }
            }
            catch (OperationCanceledException) { }
        }

        private byte[] Answer(byte[] request)
        {
            if (request[0] == 11)   // list the keys
                return _key is null ? [12, 0, 0, 0, 0] : [12, 0, 0, 0, 1, .. Text([.. Text("ssh-ed25519"), .. Text(_key.GeneratePublicKey().GetEncoded())]), .. Text("test")];
            if (request[0] == 13 && _key is not null)   // sign: key blob, data, flags
            {
                int keyLength = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(1));
                int dataLength = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(5 + keyLength));
                var signer = new Ed25519Signer();
                signer.Init(true, _key);
                signer.BlockUpdate(request, 9 + keyLength, dataLength);
                Signatures++;
                return [14, .. Text([.. Text("ssh-ed25519"), .. Text(signer.GenerateSignature())])];
            }
            return [5];   // failure
        }

        public void Dispose() => _stop.Cancel();
    }
}
