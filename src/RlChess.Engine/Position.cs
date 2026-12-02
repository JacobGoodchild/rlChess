using System.Numerics;
using System.Text;

namespace RlChess.Engine;

[Flags]
public enum CastlingRights : byte
{
    None = 0,
    WhiteKingside = 1,
    WhiteQueenside = 2,
    BlackKingside = 4,
    BlackQueenside = 8,
    All = 15,
}

/// <summary>
/// A chess position: where the pieces are, whose turn it is, castling rights, en passant,
/// and the move clocks. It is mutable: <see cref="MakeMove"/> plays a move and
/// <see cref="UndoMove"/> takes it back. It also remembers the moves made on it, so it can
/// detect threefold repetition.
///
/// Use <see cref="Clone"/> to get an independent copy (e.g. before handing it to a player).
/// </summary>
public sealed class Position
{
    public const string StartFen = "rnbqkbnr/pppppppp/8/8/8/8/PPPPPPPP/RNBQKBNR w KQkq - 0 1";

    /// <summary>More than enough room for the moves in any legal chess position (max is 218).</summary>
    public const int MaxMoves = 256;

    private readonly Piece[] _board = new Piece[64];
    private readonly int[] _kingSquare = new int[2];
    // Bitboards (one bit per square, a1 = bit 0) kept alongside the board for speed:
    // one per piece (indexed by the Piece value) and one per colour.
    private readonly ulong[] _pieces = new ulong[16];
    private readonly ulong[] _colors = new ulong[2];
    private UndoInfo[] _history = new UndoInfo[256];
    private int _historyCount;

    private struct UndoInfo
    {
        public Move Move;
        public Piece Captured;
        public CastlingRights Castling;
        public int EnPassant;
        public int HalfmoveClock;
        public ulong Hash;
    }

    public Color SideToMove { get; private set; }
    public CastlingRights Castling { get; private set; }

    /// <summary>The square a pawn can capture onto en passant, or <see cref="Square.None"/>.</summary>
    public int EnPassantSquare { get; private set; } = Square.None;

    /// <summary>Half-moves since the last capture or pawn move (for the fifty-move rule).</summary>
    public int HalfmoveClock { get; private set; }

    public int FullmoveNumber { get; private set; } = 1;

    /// <summary>A 64-bit fingerprint of the position (Zobrist hash). Equal positions have equal hashes.</summary>
    public ulong Hash { get; private set; }

    /// <summary>Number of moves made on this object that can be undone.</summary>
    public int PlyCount => _historyCount;

    /// <summary>The most recent move made on this object, or <see cref="Move.None"/>.</summary>
    public Move LastMove => _historyCount > 0 ? _history[_historyCount - 1].Move : Move.None;

    public Piece this[int square] => _board[square];

    public int KingSquare(Color c) => _kingSquare[(int)c];

    /// <summary>Creates the standard starting position.</summary>
    public Position() : this(StartFen) { }

    public Position(string fen) => LoadFen(fen);

    private Position(Position other)
    {
        Array.Copy(other._board, _board, 64);
        Array.Copy(other._kingSquare, _kingSquare, 2);
        Array.Copy(other._pieces, _pieces, 16);
        Array.Copy(other._colors, _colors, 2);
        _history = (UndoInfo[])other._history.Clone();
        _historyCount = other._historyCount;
        SideToMove = other.SideToMove;
        Castling = other.Castling;
        EnPassantSquare = other.EnPassantSquare;
        HalfmoveClock = other.HalfmoveClock;
        FullmoveNumber = other.FullmoveNumber;
        Hash = other.Hash;
    }

    /// <summary>An independent copy, including move history (so repetition detection still works).</summary>
    public Position Clone() => new(this);

    public static Position FromFen(string fen) => new(fen);

    // ------------------------------------------------------------------ FEN

    private void LoadFen(string fen)
    {
        var parts = fen.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4) throw new FormatException("FEN needs at least 4 fields.");

        Array.Clear(_board);
        Array.Clear(_pieces);
        Array.Clear(_colors);
        _kingSquare[0] = _kingSquare[1] = Square.None;
        _historyCount = 0;

        var rows = parts[0].Split('/');
        if (rows.Length != 8) throw new FormatException("FEN board must have 8 ranks.");
        for (int r = 0; r < 8; r++)
        {
            int rank = 7 - r, file = 0;
            foreach (char ch in rows[r])
            {
                if (ch is >= '1' and <= '8') { file += ch - '0'; continue; }
                var p = PieceExtensions.PieceFromFenChar(ch);
                if (p == Piece.None || file > 7) throw new FormatException($"Bad FEN board: '{rows[r]}'.");
                _board[Square.At(file, rank)] = p;
                _pieces[(int)p] |= 1UL << Square.At(file, rank);
                _colors[(int)p.Color()] |= 1UL << Square.At(file, rank);
                if (p.Type() == PieceType.King)
                {
                    if (_kingSquare[(int)p.Color()] != Square.None) throw new FormatException("FEN has two kings of one colour.");
                    _kingSquare[(int)p.Color()] = Square.At(file, rank);
                }
                file++;
            }
            if (file != 8) throw new FormatException($"Bad FEN rank: '{rows[r]}'.");
        }
        if (_kingSquare[0] == Square.None || _kingSquare[1] == Square.None)
            throw new FormatException("FEN must have one king of each colour.");

        SideToMove = parts[1] switch
        {
            "w" => Color.White,
            "b" => Color.Black,
            _ => throw new FormatException("FEN side to move must be 'w' or 'b'."),
        };

        Castling = CastlingRights.None;
        if (parts[2] != "-")
        {
            foreach (char ch in parts[2])
            {
                Castling |= ch switch
                {
                    'K' => CastlingRights.WhiteKingside,
                    'Q' => CastlingRights.WhiteQueenside,
                    'k' => CastlingRights.BlackKingside,
                    'q' => CastlingRights.BlackQueenside,
                    _ => throw new FormatException($"Bad FEN castling field '{parts[2]}'."),
                };
            }
        }
        // Drop rights that can't be real (king or rook not on its home square).
        if (_board[Square.E1] != Piece.WhiteKing) Castling &= ~(CastlingRights.WhiteKingside | CastlingRights.WhiteQueenside);
        if (_board[Square.H1] != Piece.WhiteRook) Castling &= ~CastlingRights.WhiteKingside;
        if (_board[Square.A1] != Piece.WhiteRook) Castling &= ~CastlingRights.WhiteQueenside;
        if (_board[Square.E8] != Piece.BlackKing) Castling &= ~(CastlingRights.BlackKingside | CastlingRights.BlackQueenside);
        if (_board[Square.H8] != Piece.BlackRook) Castling &= ~CastlingRights.BlackKingside;
        if (_board[Square.A8] != Piece.BlackRook) Castling &= ~CastlingRights.BlackQueenside;

        for (int file = 0; file < 8; file++)
        {
            if (_board[Square.At(file, 0)].Type() == PieceType.Pawn || _board[Square.At(file, 7)].Type() == PieceType.Pawn)
                throw new FormatException("Pawns can't be on the first or last rank.");
        }

        EnPassantSquare = Square.None;
        if (parts[3] != "-")
        {
            int ep = Square.Parse(parts[3]);
            if (ep == Square.None) throw new FormatException($"Bad FEN en passant square '{parts[3]}'.");
            // It must be the square just behind a pawn that has just made a double step.
            var them = SideToMove.Opponent();
            int expectedRank = SideToMove == Color.White ? 5 : 2;
            int pawnSq = SideToMove == Color.White ? ep - 8 : ep + 8;
            int originSq = SideToMove == Color.White ? ep + 8 : ep - 8;
            bool plausible = Square.Rank(ep) == expectedRank
                             && _board[pawnSq] == PieceType.Pawn.Of(them)
                             && _board[ep] == Piece.None
                             && _board[originSq] == Piece.None;
            // Only keep it if a pawn could actually capture there (keeps hashes and FEN output consistent).
            if (plausible && EnPassantCaptureIsPossible(ep, SideToMove)) EnPassantSquare = ep;
        }

        // The side that just moved can't have left its own king in check.
        if (IsSquareAttacked(_kingSquare[(int)SideToMove.Opponent()], SideToMove))
            throw new FormatException("The side not to move is in check, so this position can't happen.");

        HalfmoveClock = parts.Length > 4 && int.TryParse(parts[4], out var hm) && hm >= 0 ? hm : 0;
        FullmoveNumber = parts.Length > 5 && int.TryParse(parts[5], out var fm) && fm > 0 ? fm : 1;

        Hash = ComputeHash();
    }

    public string ToFen()
    {
        var sb = new StringBuilder(90);
        for (int rank = 7; rank >= 0; rank--)
        {
            int empty = 0;
            for (int file = 0; file < 8; file++)
            {
                var p = _board[Square.At(file, rank)];
                if (p == Piece.None) { empty++; continue; }
                if (empty > 0) { sb.Append(empty); empty = 0; }
                sb.Append(p.ToFenChar());
            }
            if (empty > 0) sb.Append(empty);
            if (rank > 0) sb.Append('/');
        }
        sb.Append(SideToMove == Color.White ? " w " : " b ");
        if (Castling == CastlingRights.None) sb.Append('-');
        else
        {
            if ((Castling & CastlingRights.WhiteKingside) != 0) sb.Append('K');
            if ((Castling & CastlingRights.WhiteQueenside) != 0) sb.Append('Q');
            if ((Castling & CastlingRights.BlackKingside) != 0) sb.Append('k');
            if ((Castling & CastlingRights.BlackQueenside) != 0) sb.Append('q');
        }
        sb.Append(' ').Append(Square.Name(EnPassantSquare));
        sb.Append(' ').Append(HalfmoveClock).Append(' ').Append(FullmoveNumber);
        return sb.ToString();
    }

    public override string ToString() => ToFen();

    /// <summary>
    /// A text picture of the board, White at the bottom (upper case = White), handy when debugging:
    /// <code>Console.WriteLine(position.ToAscii());</code>
    /// </summary>
    public string ToAscii()
    {
        var sb = new StringBuilder();
        for (int rank = 7; rank >= 0; rank--)
        {
            sb.Append(rank + 1).Append(' ');
            for (int file = 0; file < 8; file++)
                sb.Append(' ').Append(_board[Square.At(file, rank)].ToFenChar());
            sb.Append('\n');
        }
        sb.Append("   a b c d e f g h\n");
        sb.Append(SideToMove == Color.White ? "White" : "Black").Append(" to move");
        return sb.ToString();
    }

    // ------------------------------------------------------------------ Hashing

    private ulong ComputeHash()
    {
        ulong h = 0;
        for (int sq = 0; sq < 64; sq++)
            if (_board[sq] != Piece.None) h ^= Zobrist.Pieces[(int)_board[sq], sq];
        h ^= Zobrist.Castling[(int)Castling];
        if (EnPassantSquare != Square.None) h ^= Zobrist.EnPassantFile[Square.File(EnPassantSquare)];
        if (SideToMove == Color.Black) h ^= Zobrist.BlackToMove;
        return h;
    }

    // ------------------------------------------------------------------ Bitboards

    /// <summary>
    /// The squares holding <paramref name="piece"/>, as a bitboard: a 64-bit number with bit n set when
    /// square n (a1 = 0, h8 = 63) holds it. Count them with <c>BitOperations.PopCount</c>.
    /// </summary>
    public ulong PieceBitboard(Piece piece) => _pieces[(int)piece];

    /// <summary>The squares holding pieces of colour <paramref name="c"/>, as a bitboard.</summary>
    public ulong ColorBitboard(Color c) => _colors[(int)c];

    /// <summary>All occupied squares, as a bitboard.</summary>
    public ulong Occupied => _colors[0] | _colors[1];

    /// <summary>How many pieces of this kind are on the board (e.g. for counting material).</summary>
    public int Count(Piece piece) => BitOperations.PopCount(_pieces[(int)piece]);

    /// <summary>The squares a piece standing on <paramref name="sq"/> attacks (with the board as it is), as a bitboard.</summary>
    public ulong AttacksFrom(int sq)
    {
        var p = _board[sq];
        return p.Type() switch
        {
            PieceType.Pawn => Bitboards.PawnAttacks[((int)p.Color()) * 64 + sq],
            PieceType.Knight => Bitboards.Knight[sq],
            PieceType.Bishop => Bitboards.Bishop(sq, Occupied),
            PieceType.Rook => Bitboards.Rook(sq, Occupied),
            PieceType.Queen => Bitboards.Rook(sq, Occupied) | Bitboards.Bishop(sq, Occupied),
            PieceType.King => Bitboards.King[sq],
            _ => 0,
        };
    }

    /// <summary>The pieces of colour <paramref name="by"/> attacking <paramref name="sq"/>, as a bitboard.</summary>
    public ulong AttackersTo(int sq, Color by) => AttackersTo(sq, by, Occupied);

    private ulong AttackersTo(int sq, Color by, ulong occupied)
    {
        int c = (int)by << 3;
        var pc = _pieces;
        ulong queens = pc[c | (int)PieceType.Queen];
        return (Bitboards.PawnAttacks[((int)by ^ 1) * 64 + sq] & pc[c | (int)PieceType.Pawn])
             | (Bitboards.Knight[sq] & pc[c | (int)PieceType.Knight])
             | (Bitboards.King[sq] & pc[c | (int)PieceType.King])
             | (Bitboards.Rook(sq, occupied) & (pc[c | (int)PieceType.Rook] | queens))
             | (Bitboards.Bishop(sq, occupied) & (pc[c | (int)PieceType.Bishop] | queens));
    }

    private bool IsAttacked(int sq, Color by, ulong occupied)
    {
        int c = (int)by << 3;
        var pc = _pieces;
        if ((Bitboards.PawnAttacks[((int)by ^ 1) * 64 + sq] & pc[c | (int)PieceType.Pawn]) != 0) return true;
        if ((Bitboards.Knight[sq] & pc[c | (int)PieceType.Knight]) != 0) return true;
        if ((Bitboards.King[sq] & pc[c | (int)PieceType.King]) != 0) return true;
        ulong queens = pc[c | (int)PieceType.Queen];
        ulong rq = pc[c | (int)PieceType.Rook] | queens;
        if (rq != 0 && (Bitboards.Rook(sq, occupied) & rq) != 0) return true;
        ulong bq = pc[c | (int)PieceType.Bishop] | queens;
        return bq != 0 && (Bitboards.Bishop(sq, occupied) & bq) != 0;
    }

    private void Put(int sq, Piece p)
    {
        _board[sq] = p;
        ulong bit = 1UL << sq;
        _pieces[(int)p] |= bit;
        _colors[(int)p >> 3] |= bit;
    }

    private void Remove(int sq, Piece p)
    {
        _board[sq] = Piece.None;
        ulong bit = ~(1UL << sq);
        _pieces[(int)p] &= bit;
        _colors[(int)p >> 3] &= bit;
    }

    // ------------------------------------------------------------------ Attacks

    /// <summary>Is <paramref name="sq"/> attacked by any piece of colour <paramref name="by"/>?</summary>
    public bool IsSquareAttacked(int sq, Color by) => IsAttacked(sq, by, Occupied);

    /// <summary>Is the side to move in check?</summary>
    public bool IsInCheck => IsAttacked(_kingSquare[(int)SideToMove], SideToMove.Opponent(), Occupied);

    // ------------------------------------------------------------------ Move generation

    /// <summary>All legal moves in this position, as a new list.</summary>
    public List<Move> GetLegalMoves()
    {
        Span<Move> buffer = stackalloc Move[MaxMoves];
        int n = GenerateLegalMoves(buffer);
        var list = new List<Move>(n);
        System.Runtime.InteropServices.CollectionsMarshal.SetCount(list, n);
        buffer[..n].CopyTo(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(list));
        return list;
    }

    /// <summary>
    /// Writes all legal moves into <paramref name="moves"/> (which needs room for <see cref="MaxMoves"/>)
    /// and returns how many there are. Allocation-free: use this in hot loops.
    /// </summary>
    public int GenerateLegalMoves(Span<Move> moves)
    {
        int n = GeneratePseudoLegalMoves(moves);
        var ctx = new LegalityContext(this);
        int legal = 0;
        for (int i = 0; i < n; i++)
        {
            if (IsLegalPseudoMove(moves[i], in ctx)) moves[legal++] = moves[i];
        }
        return legal;
    }

    /// <summary>True if the side to move has at least one legal move.</summary>
    public bool HasLegalMoves()
    {
        var ctx = new LegalityContext(this);
        // Quick answers first (bots ask this after almost every move): can the king step somewhere safe?
        ulong kingTargets = Bitboards.King[ctx.King] & ~_colors[(int)ctx.Us];
        while (kingTargets != 0)
        {
            int to = BitOperations.TrailingZeroCount(kingTargets); kingTargets &= kingTargets - 1;
            if (!IsAttacked(to, ctx.Us.Opponent(), ctx.Occupied ^ (1UL << ctx.King))) return true;
        }
        if (ctx.CheckMask == 0) return false; // double check and the king can't move: checkmate
        Span<Move> moves = stackalloc Move[MaxMoves];
        int n = GeneratePseudoLegalMoves(moves);
        for (int i = 0; i < n; i++)
        {
            if (IsLegalPseudoMove(moves[i], in ctx)) return true;
        }
        return false;
    }

    /// <summary>What the legality test needs to know about the position, worked out once per move list.</summary>
    private readonly struct LegalityContext
    {
        public readonly Color Us;
        public readonly int King;
        public readonly ulong Checkers, Pinned, Occupied;
        /// <summary>Where a non-king move must land when in check: capture the checker or block it.</summary>
        public readonly ulong CheckMask;

        public LegalityContext(Position p)
        {
            Us = p.SideToMove;
            King = p._kingSquare[(int)Us];
            Occupied = p.Occupied;
            Checkers = p.AttackersTo(King, Us.Opponent(), Occupied);
            Pinned = p.PinnedPieces(Us);
            CheckMask = Checkers == 0 ? ~0UL
                : BitOperations.PopCount(Checkers) > 1 ? 0UL
                : Checkers | Bitboards.Between[King * 64 + BitOperations.TrailingZeroCount(Checkers)];
        }
    }

    /// <summary>
    /// Does this pseudo-legal move leave our king safe? Worked out without playing it: the king mustn't
    /// step onto an attacked square; other pieces must deal with any check and, if pinned, stay on the
    /// line to the king. En passant (which can uncover a check along the rank) is tried on the board.
    /// </summary>
    private bool IsLegalPseudoMove(Move m, in LegalityContext ctx)
    {
        int from = m.From, to = m.To;
        if (from == ctx.King)
            return !IsAttacked(to, ctx.Us.Opponent(), ctx.Occupied ^ (1UL << from));
        if (m.IsEnPassant)
        {
            MakeMoveInternal(m, updateHash: false);
            bool ok = !IsSquareAttacked(ctx.King, ctx.Us.Opponent());
            UnmakeMoveInternal();
            return ok;
        }
        if ((ctx.CheckMask & (1UL << to)) == 0) return false;
        if ((ctx.Pinned & (1UL << from)) != 0 && (Bitboards.Line[ctx.King * 64 + from] & (1UL << to)) == 0) return false;
        return true;
    }

    /// <summary>Bit mask of our pieces that stand alone between our king and an enemy rook/bishop/queen.</summary>
    private ulong PinnedPieces(Color us)
    {
        int king = _kingSquare[(int)us];
        int c = (int)us.Opponent() << 3;
        ulong queens = _pieces[c | (int)PieceType.Queen];
        ulong snipers = (Bitboards.Rook(king, 0) & (_pieces[c | (int)PieceType.Rook] | queens))
                      | (Bitboards.Bishop(king, 0) & (_pieces[c | (int)PieceType.Bishop] | queens));
        ulong occupied = Occupied, ours = _colors[(int)us], pinned = 0;
        while (snipers != 0)
        {
            int s = BitOperations.TrailingZeroCount(snipers);
            snipers &= snipers - 1;
            ulong between = Bitboards.Between[king * 64 + s] & occupied;
            if (between != 0 && (between & (between - 1)) == 0 && (between & ours) != 0) pinned |= between;
        }
        return pinned;
    }

    /// <summary>Is <paramref name="move"/> one of the legal moves here? (Matches from, to and promotion.)</summary>
    public bool IsLegal(Move move) => TryFindLegalMove(move.From, move.To, move.Promotion, out _);

    /// <summary>
    /// Finds the legal move going from <paramref name="from"/> to <paramref name="to"/>
    /// (with the given promotion piece, if any). Handy for UIs, which only know the squares.
    /// </summary>
    public bool TryFindLegalMove(int from, int to, PieceType promotion, out Move move)
    {
        Span<Move> moves = stackalloc Move[MaxMoves];
        int n = GenerateLegalMoves(moves);
        for (int i = 0; i < n; i++)
        {
            if (moves[i].From == from && moves[i].To == to && moves[i].Promotion == promotion)
            {
                move = moves[i];
                return true;
            }
        }
        move = Move.None;
        return false;
    }

    private int GeneratePseudoLegalMoves(Span<Move> moves)
    {
        int n = 0;
        var us = SideToMove;
        int c = (int)us << 3;
        ulong ours = _colors[(int)us], theirs = _colors[(int)us ^ 1], occupied = ours | theirs;
        ulong notOurs = ~ours;
        var pc = _pieces;

        n = GeneratePawnMoves(us, theirs, occupied, moves, n);

        ulong bb = pc[c | (int)PieceType.Knight];
        while (bb != 0)
        {
            int from = BitOperations.TrailingZeroCount(bb); bb &= bb - 1;
            n = AddTargets(from, Bitboards.Knight[from] & notOurs, theirs, moves, n);
        }
        bb = pc[c | (int)PieceType.Bishop] | pc[c | (int)PieceType.Queen];
        while (bb != 0)
        {
            int from = BitOperations.TrailingZeroCount(bb); bb &= bb - 1;
            n = AddTargets(from, Bitboards.Bishop(from, occupied) & notOurs, theirs, moves, n);
        }
        bb = pc[c | (int)PieceType.Rook] | pc[c | (int)PieceType.Queen];
        while (bb != 0)
        {
            int from = BitOperations.TrailingZeroCount(bb); bb &= bb - 1;
            n = AddTargets(from, Bitboards.Rook(from, occupied) & notOurs, theirs, moves, n);
        }
        int king = _kingSquare[(int)us];
        n = AddTargets(king, Bitboards.King[king] & notOurs, theirs, moves, n);

        n = GenerateCastling(us, moves, n);
        return n;
    }

    private static int AddTargets(int from, ulong targets, ulong theirs, Span<Move> moves, int n)
    {
        while (targets != 0)
        {
            int to = BitOperations.TrailingZeroCount(targets); targets &= targets - 1;
            moves[n++] = (theirs & (1UL << to)) != 0
                ? new Move(from, to, PieceType.None, MoveFlags.Capture)
                : new Move(from, to);
        }
        return n;
    }

    private int GeneratePawnMoves(Color us, ulong theirs, ulong occupied, Span<Move> moves, int n)
    {
        ulong pawns = _pieces[((int)us << 3) | (int)PieceType.Pawn];
        int forward = us == Color.White ? 8 : -8;
        int startRank = us == Color.White ? 1 : 6;
        int promoRank = us == Color.White ? 7 : 0;

        while (pawns != 0)
        {
            int from = BitOperations.TrailingZeroCount(pawns); pawns &= pawns - 1;
            int one = from + forward;
            if ((occupied & (1UL << one)) == 0)
            {
                if (Square.Rank(one) == promoRank) n = AddPromotions(from, one, MoveFlags.None, moves, n);
                else
                {
                    moves[n++] = new Move(from, one);
                    if (Square.Rank(from) == startRank)
                    {
                        int two = one + forward;
                        if ((occupied & (1UL << two)) == 0) moves[n++] = new Move(from, two, PieceType.None, MoveFlags.DoublePawnPush);
                    }
                }
            }

            ulong attacks = Bitboards.PawnAttacks[((int)us) * 64 + from];
            ulong captures = attacks & theirs;
            while (captures != 0)
            {
                int to = BitOperations.TrailingZeroCount(captures); captures &= captures - 1;
                if (Square.Rank(to) == promoRank) n = AddPromotions(from, to, MoveFlags.Capture, moves, n);
                else moves[n++] = new Move(from, to, PieceType.None, MoveFlags.Capture);
            }
            if (EnPassantSquare != Square.None && (attacks & (1UL << EnPassantSquare)) != 0)
                moves[n++] = new Move(from, EnPassantSquare, PieceType.None, MoveFlags.Capture | MoveFlags.EnPassant);
        }
        return n;
    }

    private static int AddPromotions(int from, int to, MoveFlags flags, Span<Move> moves, int n)
    {
        moves[n++] = new Move(from, to, PieceType.Queen, flags);
        moves[n++] = new Move(from, to, PieceType.Rook, flags);
        moves[n++] = new Move(from, to, PieceType.Bishop, flags);
        moves[n++] = new Move(from, to, PieceType.Knight, flags);
        return n;
    }

    private int GenerateCastling(Color us, Span<Move> moves, int n)
    {
        var them = us.Opponent();
        if (us == Color.White)
        {
            if ((Castling & (CastlingRights.WhiteKingside | CastlingRights.WhiteQueenside)) == 0) return n;
            if (IsSquareAttacked(Square.E1, them)) return n; // can't castle out of check
            if ((Castling & CastlingRights.WhiteKingside) != 0
                && _board[Square.F1] == Piece.None && _board[Square.G1] == Piece.None
                && !IsSquareAttacked(Square.F1, them)) // can't pass through check (landing square is checked later)
                moves[n++] = new Move(Square.E1, Square.G1, PieceType.None, MoveFlags.Castling);
            if ((Castling & CastlingRights.WhiteQueenside) != 0
                && _board[Square.D1] == Piece.None && _board[Square.C1] == Piece.None && _board[Square.B1] == Piece.None
                && !IsSquareAttacked(Square.D1, them))
                moves[n++] = new Move(Square.E1, Square.C1, PieceType.None, MoveFlags.Castling);
        }
        else
        {
            if ((Castling & (CastlingRights.BlackKingside | CastlingRights.BlackQueenside)) == 0) return n;
            if (IsSquareAttacked(Square.E8, them)) return n;
            if ((Castling & CastlingRights.BlackKingside) != 0
                && _board[Square.F8] == Piece.None && _board[Square.G8] == Piece.None
                && !IsSquareAttacked(Square.F8, them))
                moves[n++] = new Move(Square.E8, Square.G8, PieceType.None, MoveFlags.Castling);
            if ((Castling & CastlingRights.BlackQueenside) != 0
                && _board[Square.D8] == Piece.None && _board[Square.C8] == Piece.None && _board[Square.B8] == Piece.None
                && !IsSquareAttacked(Square.D8, them))
                moves[n++] = new Move(Square.E8, Square.C8, PieceType.None, MoveFlags.Castling);
        }
        return n;
    }

    private bool EnPassantCaptureIsPossible(int epSquare, Color capturer) =>
        (Bitboards.PawnAttacks[((int)capturer ^ 1) * 64 + epSquare] & _pieces[((int)capturer << 3) | (int)PieceType.Pawn]) != 0;

    // ------------------------------------------------------------------ Make / undo

    /// <summary>
    /// Plays a move. The move should be legal (e.g. from <see cref="GetLegalMoves"/>);
    /// use <see cref="TryFindLegalMove"/> or <see cref="IsLegal"/> to check moves from outside.
    /// </summary>
    public void MakeMove(Move move) => MakeMoveInternal(move, updateHash: true);

    /// <summary>Takes back the last move made with <see cref="MakeMove"/>.</summary>
    public void UndoMove()
    {
        if (_historyCount == 0) throw new InvalidOperationException("No move to undo.");
        UnmakeMoveInternal();
    }

    private void MakeMoveInternal(Move m, bool updateHash)
    {
        if (_historyCount == _history.Length) Array.Resize(ref _history, _history.Length * 2);
        ref var undo = ref _history[_historyCount++];
        undo.Move = m;
        undo.Castling = Castling;
        undo.EnPassant = EnPassantSquare;
        undo.HalfmoveClock = HalfmoveClock;
        undo.Hash = Hash;

        var b = _board;
        int from = m.From, to = m.To;
        var piece = b[from];
        var us = SideToMove;
        ulong h = Hash;

        if (updateHash && EnPassantSquare != Square.None) h ^= Zobrist.EnPassantFile[Square.File(EnPassantSquare)];
        EnPassantSquare = Square.None;

        // Captures
        Piece captured;
        if (m.IsEnPassant)
        {
            int capSq = us == Color.White ? to - 8 : to + 8;
            captured = b[capSq];
            Remove(capSq, captured);
            if (updateHash) h ^= Zobrist.Pieces[(int)captured, capSq];
        }
        else
        {
            captured = b[to];
            if (captured != Piece.None)
            {
                Remove(to, captured);
                if (updateHash) h ^= Zobrist.Pieces[(int)captured, to];
            }
        }
        undo.Captured = captured;

        // Move the piece (promoting if needed)
        var placed = m.IsPromotion ? m.Promotion.Of(us) : piece;
        Remove(from, piece);
        Put(to, placed);
        if (updateHash) h ^= Zobrist.Pieces[(int)piece, from] ^ Zobrist.Pieces[(int)placed, to];

        if (piece.Type() == PieceType.King)
        {
            _kingSquare[(int)us] = to;
            if (m.IsCastling)
            {
                int rookFrom, rookTo;
                if (to > from) { rookFrom = from + 3; rookTo = from + 1; }
                else { rookFrom = from - 4; rookTo = from - 1; }
                var rook = b[rookFrom];
                Remove(rookFrom, rook);
                Put(rookTo, rook);
                if (updateHash) h ^= Zobrist.Pieces[(int)rook, rookFrom] ^ Zobrist.Pieces[(int)rook, rookTo];
            }
        }

        // Castling rights: lost when the king or a rook moves, or a rook is captured on its home square.
        var newCastling = Castling & Tables.CastlingMask[from] & Tables.CastlingMask[to];
        if (updateHash && newCastling != Castling) h ^= Zobrist.Castling[(int)Castling] ^ Zobrist.Castling[(int)newCastling];
        Castling = newCastling;

        HalfmoveClock = piece.Type() == PieceType.Pawn || captured != Piece.None ? 0 : HalfmoveClock + 1;

        if ((m.Flags & MoveFlags.DoublePawnPush) != 0)
        {
            int ep = (from + to) >> 1;
            if (EnPassantCaptureIsPossible(ep, us.Opponent()))
            {
                EnPassantSquare = ep;
                if (updateHash) h ^= Zobrist.EnPassantFile[Square.File(ep)];
            }
        }

        if (us == Color.Black) FullmoveNumber++;
        SideToMove = us.Opponent();
        if (updateHash) h ^= Zobrist.BlackToMove;
        Hash = h;
    }

    private void UnmakeMoveInternal()
    {
        ref var undo = ref _history[--_historyCount];
        var m = undo.Move;
        var b = _board;
        int from = m.From, to = m.To;

        SideToMove = SideToMove.Opponent();
        var us = SideToMove;
        if (us == Color.Black) FullmoveNumber--;

        var moved = b[to];
        var original = m.IsPromotion ? PieceType.Pawn.Of(us) : moved;
        Remove(to, moved);
        Put(from, original);

        if (undo.Captured != Piece.None)
            Put(m.IsEnPassant ? (us == Color.White ? to - 8 : to + 8) : to, undo.Captured);

        if (original.Type() == PieceType.King)
        {
            _kingSquare[(int)us] = from;
            if (m.IsCastling)
            {
                int rookFrom, rookTo;
                if (to > from) { rookFrom = from + 3; rookTo = from + 1; }
                else { rookFrom = from - 4; rookTo = from - 1; }
                var rook = b[rookTo];
                Remove(rookTo, rook);
                Put(rookFrom, rook);
            }
        }

        Castling = undo.Castling;
        EnPassantSquare = undo.EnPassant;
        HalfmoveClock = undo.HalfmoveClock;
        Hash = undo.Hash;
    }

    // ------------------------------------------------------------------ Game-ending rules

    public bool IsCheckmate => IsInCheck && !HasLegalMoves();
    public bool IsStalemate => !IsInCheck && !HasLegalMoves();

    /// <summary>
    /// True if this exact position (same pieces, side to move, castling and en passant rights)
    /// has now occurred at least three times in the moves made on this object.
    /// </summary>
    public bool IsThreefoldRepetition
    {
        get
        {
            int count = 1;
            // Only positions since the last capture/pawn move can repeat, and only with the same side to move.
            int limit = Math.Min(HalfmoveClock, _historyCount);
            for (int i = 2; i <= limit; i += 2)
            {
                if (_history[_historyCount - i].Hash == Hash && ++count >= 3) return true;
            }
            return false;
        }
    }

    public bool IsFiftyMoveRule => HalfmoveClock >= 100;

    /// <summary>
    /// Neither side can possibly checkmate: K v K, K+minor v K, or only bishops all on one square colour.
    /// </summary>
    public bool IsInsufficientMaterial
    {
        get
        {
            var pc = _pieces;
            if ((pc[(int)Piece.WhitePawn] | pc[(int)Piece.BlackPawn] | pc[(int)Piece.WhiteRook] | pc[(int)Piece.BlackRook]
                 | pc[(int)Piece.WhiteQueen] | pc[(int)Piece.BlackQueen]) != 0) return false;
            ulong knights = pc[(int)Piece.WhiteKnight] | pc[(int)Piece.BlackKnight];
            ulong bishops = pc[(int)Piece.WhiteBishop] | pc[(int)Piece.BlackBishop];
            if (BitOperations.PopCount(knights | bishops) <= 1) return true;
            const ulong light = 0x55AA55AA55AA55AAUL; // the light squares (b1, a2, ...)
            return knights == 0 && ((bishops & light) == 0 || (bishops & ~light) == 0);
        }
    }

    /// <summary>
    /// The result of the game in this position. Checkmate and stalemate first, then the automatic
    /// draws (insufficient material, fifty-move rule, threefold repetition).
    /// </summary>
    public GameResult GetResult()
    {
        if (!HasLegalMoves())
        {
            return IsInCheck
                ? GameResult.Win(SideToMove.Opponent(), GameEndReason.Checkmate)
                : GameResult.Draw(GameEndReason.Stalemate);
        }
        if (IsInsufficientMaterial) return GameResult.Draw(GameEndReason.InsufficientMaterial);
        if (IsFiftyMoveRule) return GameResult.Draw(GameEndReason.FiftyMoveRule);
        if (IsThreefoldRepetition) return GameResult.Draw(GameEndReason.ThreefoldRepetition);
        return GameResult.Ongoing;
    }
}
