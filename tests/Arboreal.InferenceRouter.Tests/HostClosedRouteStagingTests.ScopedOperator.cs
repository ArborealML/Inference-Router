using System.Text;
using System.Text.Json;
using Arboreal.InferenceRouter.Cli;

namespace Arboreal.InferenceRouter.Tests;

public sealed partial class HostClosedRouteStagingTests
{
    private async Task CheckScopedOperatorAsync(string binary, string group, Guid store, string ticket, int port, string pin,
        string financialProof, string readProof, string unrelatedGroup, CancellationToken ct)
    {
        var dir = IngressDirectory("financial-reader");
        var path = Path.Combine(dir, "read.json");
        var enrollment = new OperatorEnrollment(1, new UriBuilder("https", "127.0.0.1", port).Uri, group, store, pin, "read.proof");
        async Task InstallAsync(OperatorEnrollment record, string proof)
        {
            await WriteIngressAssetAsync(dir, "read.json", JsonSerializer.SerializeToUtf8Bytes(record, OperatorJson.Default.OperatorEnrollment), ct);
            await WriteIngressAssetAsync(dir, "read.proof", Encoding.ASCII.GetBytes(proof), ct);
        }
        async Task<OperatorReadback> ReadAsync(params string[] args)
        {
            await using var child = StockChild.Start(binary, ["--json", .. args, "--read-enrollment=" + path]);
            var line = await child.ReadReadyAsync(ct);
            Assert.Equal(0, await child.WaitForExitAsync(ct));
            return Assert.IsType<OperatorReadback>(JsonSerializer.Deserialize(line, OperatorJson.Default.OperatorReadback));
        }
        await InstallAsync(enrollment, financialProof);
        var aggregate = await ReadAsync("status");
        Assert.Equal(store, aggregate.PolicyStore);
        Assert.Equal(group, aggregate.Group);
        Assert.True(aggregate.CommercialLiability?.UnresolvedMicroUsd > 0);
        Assert.Equal(100L, aggregate.CommercialLiability?.LimitMicroUsd);
        Assert.True(aggregate.CommercialLiability?.WriterCurrent);
        Assert.Equal(0L, aggregate.CommercialLiability?.QuarantinedAttempts);
        Assert.Equal(0L, aggregate.CommercialLiability?.SettledMicroUsd);
        await InstallAsync(enrollment, readProof);
        var exact = await ReadAsync("tickets", ticket);
        Assert.Null(exact.CommercialLiability);
        Assert.Equal(ticket, exact.Ticket?.Id);
        Assert.True(exact.Ticket?.MaximumMicroUsd > 0);
        Assert.Null(exact.Ticket?.VerifiedSettlementMicroUsd);

        foreach (var bad in new[] { enrollment with { Group = unrelatedGroup }, enrollment with { PolicyStore = Guid.NewGuid() },
            enrollment with { LeafSha256 = new string('0', 64) } })
        {
            await InstallAsync(bad, readProof);
            await using var refused = StockChild.Start(binary, "tickets", ticket, "--read-enrollment", path);
            Assert.Equal(1, await refused.WaitForExitAsync(ct));
            Assert.DoesNotContain(readProof, await refused.ReadErrorsAsync(), StringComparison.Ordinal);
        }

        await InstallAsync(enrollment, financialProof);
        // The subprocess owns a disposable terminal. Rotate its proof after a financial frame, then require that it is erased.
        const string terminal = """
            import os, pty, select, subprocess, sys, termios, time
            binary, enrollment, ticket, proof = sys.argv[1:]
            master, slave = pty.openpty()
            termios.tcsetwinsize(slave, (52, 150))
            os.environ["TERM"] = "xterm-256color"
            with subprocess.Popen([binary, 'top', '--read-enrollment', enrollment],
                                  stdin=slave, stdout=slave, stderr=slave) as child:
                def expect(value, timeout):
                    seen = b''
                    deadline = time.monotonic() + timeout
                    while value not in seen and time.monotonic() < deadline:
                        if select.select([master], [], [], .1)[0]:
                            seen += os.read(master, 16384)
                    return value in seen
                try:
                    assert expect(b'Group in flight', 12), 'missing scoped engine tab'
                    os.write(master, b'\x1b[C')
                    assert expect(b'Group queued', 4), 'missing scoped queue tab'
                    os.write(master, b'\x1b[C')
                    assert expect(ticket.encode(), 8), 'paid ticket missing from group activity'
                    # The latest event can be a group-level notice. Inspect ticket rows in the same view.
                    for row in range(12):
                        os.write(master, b'\r')
                        if expect(b'Verified journal settlement', 2):
                            break
                        os.write(master, b'\x1b[B')
                    else:
                        raise AssertionError('group event did not open a ticket receipt')
                    with open(proof, 'w') as f:
                        f.write('x' * 43)
                    assert child.wait(timeout=8) == 1
                    after = b''
                    while select.select([master], [], [], .05)[0]:
                        after += os.read(master, 8192)
                    assert b'Scoped operator read unavailable' in after
                    assert b'journal attempt' not in after.split(b'Scoped operator read unavailable')[-1]
                finally:
                    child.kill()
                    os.close(master)
                    os.close(slave)
            """;
        await using var top = StockChild.Start("python3", "-I", "-c", terminal, binary, path, ticket, Path.Combine(dir, "read.proof"));
        Assert.True(await top.WaitForExitAsync(ct) == 0, await top.ReadErrorsAsync());
    }
}
