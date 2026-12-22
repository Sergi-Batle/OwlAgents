using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OwlAgents.Contracts.Agents;
using OwlAgents.Core.Services.Agents;
using Xunit;

namespace OwlAgents.Tests.Unit;

// El writer sostiene el invariante CONCAT: el texto logico de un mensaje es la concatenacion de sus
// Chunk en orden de publicacion (el Seq lo asigna el INSERT en ese mismo orden).
public sealed class SessionOutputWriterTests
{
    private sealed class Recorder
    {
        public List<SessionOutputEvent> Events { get; } = [];
        private readonly object _gate = new();
        private readonly int _delayMs;

        public Recorder(int delayMs = 0) => _delayMs = delayMs;

        public async Task Publish(SessionOutputEvent evt, CancellationToken ct)
        {
            if (_delayMs > 0) await Task.Delay(_delayMs, ct);
            lock (_gate) Events.Add(evt);
        }

        public string TextOf(string messageId)
        {
            lock (_gate)
                return string.Concat(Events.Where(e => e.MessageId == messageId).Select(e => e.Chunk));
        }
    }

    private static SessionOutputWriter Create(Recorder recorder, string provider = "test")
        => new("session-1", "external-1", provider, recorder.Publish);

    [Fact]
    public async Task Seal_SinDeltas_PublicaTextoCompletoComoFinal()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder);

        await writer.Seal("m1", "agent", canonico: "hola mundo");

        var evt = Assert.Single(recorder.Events);
        Assert.Equal("final", evt.Phase);
        Assert.Equal("hola mundo", evt.Chunk);
        Assert.Equal("m1", evt.MessageId);
    }

    [Fact]
    public async Task Deltas_MasSello_ConcatenanElTextoSinDuplicar()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder);

        writer.AppendDelta("m1", "agent", "hola ");
        writer.AppendDelta("m1", "agent", "mundo");
        await writer.Seal("m1", "agent", canonico: "hola mundo");

        Assert.Equal("hola mundo", recorder.TextOf("m1"));
        Assert.Equal("final", recorder.Events[^1].Phase);
        Assert.Equal("", recorder.Events[^1].Chunk);
    }

    [Fact]
    public async Task Sello_ConCanonicoRecortado_NoDuplicaElWhitespaceFinal()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder);

        writer.AppendDelta("m1", "agent", "hola mundo\n\n");
        await writer.Seal("m1", "agent", canonico: "hola mundo");

        Assert.Equal("final", recorder.Events[^1].Phase);
        Assert.Equal("hola mundo\n\n", recorder.TextOf("m1"));
    }

    [Fact]
    public async Task Sello_ConCanonicoDivergente_EmiteRewrite()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder);

        writer.AppendDelta("m1", "agent", "texto viejo");
        await writer.Seal("m1", "agent", canonico: "texto nuevo");

        var final = recorder.Events[^1];
        Assert.Equal("rewrite", final.Phase);
        Assert.Equal("texto nuevo", final.Chunk);
    }

    [Fact]
    public async Task Publicaciones_MantienenElOrdenAunqueElSinkSeaLento()
    {
        // El sink tarda: sin cadena de publicacion, el flush por tamaño (fire-and-forget) podria
        // colarse detras del sello y romper el orden del CONCAT.
        var recorder = new Recorder(delayMs: 15);
        await using var writer = Create(recorder);

        var largo = new string('a', 300);
        writer.AppendDelta("m1", "agent", largo);       // fuerza flush por CoalesceChars
        writer.AppendDelta("m1", "agent", "-fin");
        await writer.Seal("m1", "agent", canonico: largo + "-fin");

        Assert.Equal(largo + "-fin", recorder.TextOf("m1"));
        Assert.All(recorder.Events[..^1], e => Assert.Equal("part", e.Phase));
        Assert.Equal("final", recorder.Events[^1].Phase);
    }

    [Fact]
    public async Task PartesYSello_UsanSourceEventIdEstable()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder, "codex");

        writer.AppendDelta("m1", "agent", new string('b', 300));
        await writer.FlushAsync();
        await writer.Seal("m1", "agent", canonico: null);

        Assert.Equal("codex:external-1:m1:p1", recorder.Events[0].SourceEventId);
        Assert.Equal("codex:external-1:m1:final", recorder.Events[^1].SourceEventId);
        Assert.Equal(recorder.Events.Select(e => e.SourceEventId).Distinct().Count(), recorder.Events.Count);
    }

    [Fact]
    public async Task Sello_DosVeces_NoRepiteFila()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder);

        await writer.Seal("m1", "agent", canonico: "uno");
        await writer.Seal("m1", "agent", canonico: "uno");

        Assert.Single(recorder.Events);
    }

    [Fact]
    public async Task PublishTool_VuelcaLaSalidaEnVivoAntesDelCierre()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder);

        writer.AppendDetail("t1", "linea 1\n");
        await writer.PublishTool("t1", "command", "git status", "salida final\nexit 0", phase: "final");

        Assert.Equal(2, recorder.Events.Count);
        Assert.Equal("part", recorder.Events[0].Phase);
        Assert.Equal("linea 1\n", recorder.Events[0].Detail);
        Assert.Equal("final", recorder.Events[1].Phase);
        Assert.Equal("command", recorder.Events[1].Stream);
        Assert.Equal("git status", recorder.Events[1].Title);
    }

    [Fact]
    public async Task Dispose_VuelcaLosPendientes()
    {
        var recorder = new Recorder();
        var writer = Create(recorder);

        writer.AppendDelta("m1", "agent", "sin sellar");
        await writer.DisposeAsync();

        var evt = Assert.Single(recorder.Events);
        Assert.Equal("part", evt.Phase);
        Assert.Equal("sin sellar", evt.Chunk);
    }

    // El MessageId lo fabrica el proveedor y no esta acotado: por encima del ancho de columna degrada
    // a hash estable, y deltas y sellado tienen que caer en el MISMO id o el CONCAT se parte.
    [Fact]
    public async Task MessageIdLargo_DegradaAHashEstable_YMantieneElConcat()
    {
        var recorder = new Recorder();
        await using var writer = Create(recorder);
        var largo = "grok:" + new string('x', 400);

        writer.AppendDelta(largo, "agent", "Hola ");
        await writer.Seal(largo, "agent", canonico: "Hola mundo");

        var ids = recorder.Events.Select(e => e.MessageId!).Distinct().ToList();
        var id = Assert.Single(ids);
        Assert.StartsWith("msg:", id);
        Assert.True(id.Length <= 200);
        Assert.Equal("Hola mundo", recorder.TextOf(id));
    }

    // Perder una fila deja la sesion muda: el writer tiene que dejar rastro visible en el stream por
    // defecto ademas de loguearlo, y una sola vez aunque sigan fallando filas.
    [Fact]
    public async Task PublicacionFallida_DejaUnaMarcaVisibleEnElStreamAgente()
    {
        var recorder = new Recorder();
        var fallos = 0;
        await using var writer = new SessionOutputWriter("session-1", "external-1", "grok",
            async (evt, ct) =>
            {
                if (evt.Phase == "final" && evt.MessageId is not null)
                {
                    Interlocked.Increment(ref fallos);
                    throw new InvalidOperationException("String or binary data would be truncated");
                }
                await recorder.Publish(evt, ct);
            });

        await writer.Seal("m1", "agent", canonico: "texto 1");
        await writer.Seal("m2", "agent", canonico: "texto 2");
        await writer.DrainAsync();

        Assert.Equal(2, fallos);
        var marca = Assert.Single(recorder.Events, e => e.SourceEventId == "owl:output-degraded:grok");
        Assert.Equal("agent", marca.Stream);
        Assert.Null(marca.MessageId);
        Assert.Contains("incompleta", marca.Chunk);
    }
}
