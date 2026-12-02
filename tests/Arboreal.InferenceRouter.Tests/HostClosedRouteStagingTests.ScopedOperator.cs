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
        var financialTicket = await ReadAsync("tickets", ticket);
        Assert.Equal(ticket, financialTicket.Ticket?.Id);
        Assert.Equal("Completed", financialTicket.Ticket?.State);
        // The subprocess owns a disposable terminal. Select an exact activity row before opening it.
        const string terminal = """
            import errno, os, pty, select, subprocess, sys, termios, time
            binary, enrollment, ticket, proof, mode = sys.argv[1:]
            master, slave = pty.openpty()
            termios.tcsetwinsize(slave, (20 if mode == 'compact' else 52, 150))
            os.environ["TERM"] = "xterm-256color"
            args = [binary, 'top', '--read-enrollment', enrollment]
            if mode != 'activity':
                args += ['--ticket', ticket]
            with subprocess.Popen(args, stdin=slave, stdout=slave, stderr=slave) as child:
                pending = bytearray()

                def receive(timeout):
                    if not select.select([master], [], [], timeout)[0]:
                        return False
                    try:
                        chunk = os.read(master, 16384)
                    except OSError as error:
                        if error.errno != errno.EIO:
                            raise
                        return False
                    pending.extend(chunk)
                    return bool(chunk)

                def expect(value, timeout):
                    deadline = time.monotonic() + timeout
                    while (position := pending.find(value)) < 0 and time.monotonic() < deadline:
                        receive(.1)
                    if position < 0:
                        return False
                    del pending[:position + len(value)]
                    return True

                ticket_bytes = ticket.encode()
                active_title = b'AIR | Ticket ' + ticket_bytes
                settlement = b'Verified journal settlement'

                def diagnostic():
                    rows, cols = termios.tcgetwinsize(slave)
                    requested = (b'Reading ticket ' + ticket_bytes) in pending
                    return (f'{mode}: pty={rows}x{cols}, exit={child.poll()}, exact_id={ticket_bytes in pending}, '
                            f'selected_request={requested}, verified_title={active_title in pending}, '
                            f'settlement_visible={settlement in pending}, '
                            f'read_unavailable={b"Scoped operator read unavailable" in pending}')

                def expect_receipt(timeout):
                    deadline = time.monotonic() + timeout
                    while (active_title not in pending or settlement not in pending) and time.monotonic() < deadline:
                        receive(.1)
                    assert active_title in pending, diagnostic()
                    assert settlement in pending, diagnostic()

                try:
                    if mode == 'activity':
                        assert expect(b'[1 Engines]', 12), 'missing scoped engine tab'
                        assert expect(b'Group in flight', 4), 'missing scoped engine counts'
                        os.write(master, b'\x1b[C')
                        assert expect(b'[2 Queues]', 4), 'missing scoped queue tab'
                        assert expect(b'Group queued', 4), 'missing scoped queue counts'
                        os.write(master, b'4')
                        assert expect(b'[4 Threads]', 4), 'missing scoped Threads tab'
                        assert expect(b'Thread previews are unavailable in this scope.', 4), 'scoped preview boundary missing'
                        os.write(master, b'5')
                        assert expect(b'[5 Funding]', 4), 'missing scoped funding tab'
                        assert expect(b'Writer current yes', 4), 'missing scoped ledger evidence'
                        os.write(master, b'3')
                        assert expect(b'[3 Activity]', 4), 'missing scoped activity tab'
                        # The detail pane displays the selected event's fields separated by spaces.
                        # Navigate before Enter so a group-only row cannot move focus to details.
                        selected = b'  ' + ticket_bytes + b'  '
                        for row in range(16):
                            if expect(selected, .4):
                                break
                            os.write(master, b'\x1b[B')
                        else:
                            raise AssertionError('paid ticket row was not selected in group activity. ' + diagnostic())
                        os.write(master, b'\r')
                    else:
                        assert expect(b'[3 Activity]', 12), 'exact ticket did not open on Activity. ' + diagnostic()

                    expect_receipt(8)
                    if mode == 'exact':
                        assert expect(b'Writer current unknown', 4), 'group ledger leaked to the read-only proof. ' + diagnostic()
                        with open(proof, 'w') as f:
                            f.write('x' * 43)
                        assert child.wait(timeout=8) == 1
                        while receive(.05):
                            pass
                        assert b'Scoped operator read unavailable' in pending
                        assert b'journal attempt' not in pending.split(b'Scoped operator read unavailable')[-1]
                    else:
                        os.write(master, b'q')
                        assert child.wait(timeout=8) == 0
                finally:
                    child.kill()
                    os.close(master)
                    os.close(slave)
            """;
        foreach (var mode in new[] { "activity", "exact", "compact" })
        {
            if (mode != "activity") await InstallAsync(enrollment, readProof);
            await using var top = StockChild.Start("python3", "-I", "-c", terminal, binary, path, ticket,
                Path.Combine(dir, "read.proof"), mode);
            Assert.True(await top.WaitForExitAsync(ct) == 0, await top.ReadErrorsAsync());
        }
    }
}
