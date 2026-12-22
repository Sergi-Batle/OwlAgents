using OwlAgents.Core.Infrastructure;
using OwlAgents.Core.Models;

namespace OwlAgents.Tests;

// El backend escribe la salida como filas append-only troceadas: una fila NO es un mensaje. Estas
// pruebas fijan la regla de plegado que aplica owl, la misma que OwlDesktop usa para pintar el chat.
public sealed class AgentTranscriptTests
{
    [Fact]
    public void PartsConcatenateAndFinalSealsTheMessage()
    {
        var messages = AgentTranscript.Fold(
        [
            Row(1, "agent", "Hola ", "m1", "part"),
            Row(2, "agent", "mundo", "m1", "part"),
            Row(3, "agent", "!", "m1", "final")
        ]);

        var message = Assert.Single(messages);
        Assert.Equal("Hola mundo!", message.Text);
        Assert.Equal("m1", message.MessageId);
        Assert.Equal(1, message.FirstSeq);
        Assert.Equal(3, message.LastSeq);
        Assert.True(message.Sealed);
    }

    // rewrite es el caso raro pero decisivo: el backend lo emite cuando lo acumulado NO es prefijo
    // del texto canonico, y su Chunk sustituye al mensaje entero en vez de sumarse.
    [Fact]
    public void RewriteReplacesEverythingAccumulated()
    {
        var messages = AgentTranscript.Fold(
        [
            Row(1, "agent", "borrador ", "m1", "part"),
            Row(2, "agent", "equivocado", "m1", "part"),
            Row(3, "agent", "texto definitivo", "m1", "rewrite")
        ]);

        var message = Assert.Single(messages);
        Assert.Equal("texto definitivo", message.Text);
        Assert.True(message.Sealed);
    }

    [Fact]
    public void FinalSuffixIsAppendedNotReplaced()
    {
        var messages = AgentTranscript.Fold(
        [
            Row(1, "agent", "medio ", "m1", "part"),
            Row(2, "agent", "texto", "m1", "final")
        ]);

        Assert.Equal("medio texto", Assert.Single(messages).Text);
    }

    // Sin MessageId cada fila es su propio mensaje: agruparlas por stream juntaria respuestas que
    // solo comparten canal.
    [Fact]
    public void RowsWithoutMessageIdStayApart()
    {
        var messages = AgentTranscript.Fold(
        [
            Row(1, "agent", "uno", null, "final"),
            Row(2, "agent", "dos", null, "final")
        ]);

        Assert.Equal(2, messages.Count);
        Assert.Equal(["uno", "dos"], messages.Select(message => message.Text));
    }

    [Fact]
    public void MessagesComeBackInSeqOrderEvenIfTheRowsDoNot()
    {
        var messages = AgentTranscript.Fold(
        [
            Row(4, "agent", "segundo", "m2", "final"),
            Row(2, "agent", "primero", "m1", "final")
        ]);

        Assert.Equal(["primero", "segundo"], messages.Select(message => message.Text));
    }

    [Fact]
    public void StreamFilterKeepsOnlyTheRequestedChannel()
    {
        SessionOutputData[] rows =
        [
            Row(1, "agent", "respuesta", "m1", "final"),
            Row(2, "reasoning", "pensando", "m2", "final"),
            Row(3, "tool", "git status", "m3", "final")
        ];

        Assert.Equal(["respuesta"], AgentTranscript.Fold(rows, "agent").Select(message => message.Text));
        Assert.Equal(3, AgentTranscript.Fold(rows, "all").Count);
        Assert.Equal(3, AgentTranscript.Fold(rows).Count);
    }

    [Fact]
    public void RenderMarksEverythingThatIsNotTheAgentAnswer()
    {
        var rendered = AgentTranscript.Render(AgentTranscript.Fold(
        [
            Row(1, "agent", "hecho", "m1", "final"),
            Row(2, "tool", "git status", "m2", "final", title: "bash")
        ]));

        Assert.Contains("hecho", rendered);
        Assert.Contains("[tool] bash", rendered);
    }

    [Fact]
    public void FoldOfNothingIsEmptyNotAnError()
    {
        Assert.Empty(AgentTranscript.Fold(null));
        Assert.Empty(AgentTranscript.Fold([]));
    }

    private static SessionOutputData Row(
        long seq, string stream, string chunk, string? messageId, string phase, string? title = null) =>
        new(
            InternalSessionId: "s1",
            Seq: seq,
            Stream: stream,
            Chunk: chunk,
            Ts: new DateTime(2026, 8, 27, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seq),
            MessageId: messageId,
            Phase: phase,
            Title: title);
}
