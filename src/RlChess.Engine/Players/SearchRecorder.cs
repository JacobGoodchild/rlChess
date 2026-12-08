using System.Text;
using System.Text.Json;

namespace RlChess.Engine.Players;

/// <summary>
/// Something a search can report to as it runs, so the website can replay "how the bot thought"
/// (the "Inside the engine" page). A bot calls these with <c>Recorder?.…</c>, so when no recorder is
/// attached nothing happens and the bot plays exactly as before.
/// </summary>
public interface ISearchRecorder
{
    /// <summary>The search starts from this position (called once, at the start of ChooseMove).</summary>
    void Begin(Position root);

    /// <summary>The search is about to try <paramref name="move"/> in the current position, with this alpha/beta window.</summary>
    void Enter(Move move, int alpha, int beta);

    /// <summary>The move last entered (and not yet left) came back with this score (centipawns, White's point of view).</summary>
    void Leave(int score);

    /// <summary>The current position stops looking at its remaining moves (an alpha-beta cut-off).</summary>
    void Cut(int alpha, int beta);

    /// <summary>The move the bot finally chose at the root.</summary>
    void Chose(Move move);
}

/// <summary>A bot that can report its search to an <see cref="ISearchRecorder"/>.</summary>
public interface ISearchRecordable
{
    ISearchRecorder? Recorder { get; set; }
}

/// <summary>Thrown by <see cref="SearchTrace"/> when a search grows past its node limit, to stop it.</summary>
public sealed class SearchTooBigException(int limit)
    : Exception($"The search looked at more than {limit:N0} positions.")
{
    public int Limit { get; } = limit;
}

/// <summary>
/// Records a whole search as a tree: every move tried, its score, and where alpha-beta cut off.
/// Every event gets a sequence number so the tree can be replayed in the order the search ran.
/// </summary>
public sealed class SearchTrace : ISearchRecorder
{
    public sealed class Node
    {
        public int Parent;
        public Move Move;
        public string San = "";
        public int Ply;
        public int Alpha, Beta;
        public int? Score;
        public int EnterSeq, LeaveSeq = -1;
        /// <summary>Sequence number of the cut-off in this position, or -1.</summary>
        public int CutSeq = -1;
        /// <summary>Moves never looked at because of the cut-off (SAN).</summary>
        public List<string>? Skipped;
        public List<int> Children = [];
        /// <summary>"mate" or "stalemate" when the game is over in this position.</summary>
        public string? End;
        /// <summary>Positions in this subtree, this one included.</summary>
        public int Size = 1;
    }

    private readonly int _maxNodes;
    private Position _pos = new();
    private readonly List<Node> _nodes = [];
    private int _current;
    private int _seq;

    public SearchTrace(int maxNodes = 300_000) => _maxNodes = maxNodes;

    public IReadOnlyList<Node> Nodes => _nodes;
    public string RootFen { get; private set; } = Position.StartFen;
    public Move? Chosen { get; private set; }
    public int Pruned { get; private set; }

    public void Begin(Position root)
    {
        _pos = root.Clone();
        RootFen = root.ToFen();
        _nodes.Clear();
        _nodes.Add(new Node { Parent = -1, Alpha = int.MinValue, Beta = int.MaxValue });
        _current = 0;
        _seq = 1;
        Pruned = 0;
        Chosen = null;
    }

    public void Enter(Move move, int alpha, int beta)
    {
        if (_nodes.Count >= _maxNodes) throw new SearchTooBigException(_maxNodes);
        var parent = _nodes[_current];
        var node = new Node
        {
            Parent = _current,
            Move = move,
            San = Notation.ToSan(_pos, move),
            Ply = parent.Ply + 1,
            Alpha = alpha,
            Beta = beta,
            EnterSeq = _seq++,
        };
        _pos.MakeMove(move);
        if (!_pos.HasLegalMoves()) node.End = _pos.IsInCheck ? "mate" : "stalemate";
        parent.Children.Add(_nodes.Count);
        _current = _nodes.Count;
        _nodes.Add(node);
    }

    public void Leave(int score)
    {
        var node = _nodes[_current];
        node.Score = score;
        node.LeaveSeq = _seq++;
        _pos.UndoMove();
        _current = node.Parent;
        _nodes[_current].Size += node.Size;
    }

    public void Cut(int alpha, int beta)
    {
        var node = _nodes[_current];
        node.CutSeq = _seq++;
        var tried = new HashSet<Move>(node.Children.Select(c => _nodes[c].Move));
        node.Skipped = _pos.GetLegalMoves().Where(m => !tried.Contains(m)).Select(m => Notation.ToSan(_pos, m)).ToList();
        Pruned += node.Skipped.Count;
    }

    public void Chose(Move move)
    {
        Chosen = move;
        var root = _nodes[0];
        root.LeaveSeq = _seq++;
        int idx = root.Children.FirstOrDefault(c => _nodes[c].Move == move, -1);
        if (idx >= 0) root.Score = _nodes[idx].Score;
    }

    /// <summary>
    /// The trace as compact JSON for the website's viewer. Positions are written ply by ply until
    /// <paramref name="maxNodes"/>; deeper ones are left out (their parents keep the counts).
    /// </summary>
    public string ToJson(string bot, int depth, double milliseconds, int maxNodes = 30_000)
    {
        // Breadth first, so a budget cut leaves whole plies.
        var include = new bool[_nodes.Count];
        // The line the bot expects is always written, however big the tree.
        include[0] = true;
        int pv = Chosen is { } chosen ? _nodes[0].Children.FirstOrDefault(c => _nodes[c].Move == chosen, -1) : -1;
        while (pv >= 0)
        {
            include[pv] = true;
            var n = _nodes[pv];
            pv = n.Children.FirstOrDefault(c => _nodes[c].Score == n.Score, -1);
        }
        int budget = maxNodes;
        var level = new List<int> { 0 };
        while (level.Count > 0 && budget > 0)
        {
            var next = new List<int>();
            foreach (var i in level)
            {
                if (!include[i] && budget-- <= 0) break;
                include[i] = true;
                next.AddRange(_nodes[i].Children);
            }
            level = next;
        }
        var index = new Dictionary<int, int>();
        for (int i = 0; i < _nodes.Count; i++) if (include[i]) index[i] = index.Count;

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("fen", RootFen);
            w.WriteString("bot", bot);
            w.WriteNumber("depth", depth);
            w.WriteNumber("ms", Math.Round(milliseconds));
            w.WriteNumber("total", _nodes.Count - 1);
            w.WriteNumber("pruned", Pruned);
            w.WriteNumber("chosen", Chosen is { } c ? _nodes[0].Children.Select(x => _nodes[x].Move).ToList().IndexOf(c) : -1);
            w.WriteNumber("lastSeq", _seq);
            // Each node: [parent, san, uci, score|null, enter, leave, cut, size, end|null, skipped|null, hiddenChildren, alpha, beta]
            w.WriteStartArray("nodes");
            for (int i = 0; i < _nodes.Count; i++)
            {
                if (!include[i]) continue;
                var n = _nodes[i];
                w.WriteStartArray();
                w.WriteNumberValue(n.Parent < 0 ? -1 : index[n.Parent]);
                w.WriteStringValue(n.San);
                w.WriteStringValue(i == 0 ? "" : n.Move.ToUci());
                if (n.Score is int s) w.WriteNumberValue(s); else w.WriteNullValue();
                w.WriteNumberValue(n.EnterSeq);
                w.WriteNumberValue(n.LeaveSeq);
                w.WriteNumberValue(n.CutSeq);
                w.WriteNumberValue(n.Size);
                if (n.End is null) w.WriteNullValue(); else w.WriteStringValue(n.End);
                if (n.Skipped is null) w.WriteNullValue(); else w.WriteStringValue(string.Join(' ', n.Skipped));
                w.WriteNumberValue(n.Children.Count(ch => !include[ch]));
                WriteBound(w, n.Alpha);
                WriteBound(w, n.Beta);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteBound(Utf8JsonWriter w, int v)
    {
        if (v == int.MinValue || v == int.MaxValue) w.WriteNullValue(); else w.WriteNumberValue(v);
    }
}
