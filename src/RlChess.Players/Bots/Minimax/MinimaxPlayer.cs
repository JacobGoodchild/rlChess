using RlChess.Engine;
using RlChess.Engine.Players;

namespace RlChess.Players.Bots.Minimax;

public class MinimaxPlayer : IPlayer, ISearchRecordable
{
    private readonly Random _random;

    
    public int Depth { get; set; }
    public string Name { get; set; } = "Minimax";

    // [search viewer] Optional: the "Inside the engine" page attaches a recorder. Null = no effect.
    public ISearchRecorder? Recorder { get; set; }
    
    public MinimaxPlayer(int depth)
    {
        Depth = depth;
        _random = new Random();
    }

    public int PieceValue(PieceType type)
    {
        int pieceScore = type switch
        {
            PieceType.Pawn => 100,
            PieceType.Knight => 300,
            PieceType.Bishop => 300,
            PieceType.Rook => 500,
            PieceType.Queen => 900,
            _ => 0
        };

        return pieceScore;
    }
    
    public int Evaluate(Position position)
    {
        int score = 0;
        
        for (int i = 0; i < 64; i++)
        {
            Piece piece = position[i];

            int pieceScore = PieceValue(piece.Type());

            if (piece.Color() == Color.Black)
            {
                pieceScore *= -1;
            }
            
            score += pieceScore;
        }

        return score;
    }

    public int GetOrderingScore(Position position, Move move)
    {
        if (move.IsCapture)
        {
            int score = 10 * PieceValue(position[move.To].Type()) - PieceValue(position[move.From].Type());
            return score;
        }
        else
        {
            return 0;
        }
    }

    public int Minimax(Position position, int depth, int alpha, int beta)
    {
        var moves = position.GetLegalMoves();
        Color sideToMove = position.SideToMove;
        int score;
        int bestScore;

        if (sideToMove == Color.White)
        {
            bestScore = int.MinValue;
        }
        else
        {
            bestScore = int.MaxValue;
        }

        //first check or checkmate/stalemate
        
        if (moves.Count == 0)
        {
            if (position.IsCheckmate)
            {
                if (sideToMove == Color.White)
                {
                    return -100_000;
                }
                else
                {
                    return 100_000;
                }
            }
            if (position.IsStalemate)
            {
                return 0;
            }
        }
        
        //base case

        if (depth == 0)
        {
            return Evaluate(position);
        }

        var sorted = moves.OrderByDescending(m => GetOrderingScore(position, m)).ToList();
        
        
        //loop through moves

        foreach (Move move in sorted)
        {
            Recorder?.Enter(move, alpha, beta); // [search viewer]
            position.MakeMove(move);

            score = Minimax(position, depth - 1,  alpha, beta);

            position.UndoMove();
            Recorder?.Leave(score); // [search viewer]

            if (sideToMove == Color.White)
            {
                if (score > bestScore)
                {
                    bestScore = score; // for future move analysis - new benchmark
                    
                    //alpha-beta pruning - speed_____________________________________
                    
                    alpha = Math.Max(alpha, bestScore); //find the best score white is guarenteed

                    if (alpha >= beta) //break if black has something better
                    {
                        Recorder?.Cut(alpha, beta); // [search viewer]
                        break;
                    }
                }
            }
            else
            {
                if (score < bestScore)
                {
                    bestScore = score;
                    
                    beta = Math.Min(beta, bestScore); //find the best score black is guarenteed

                    if (alpha >= beta) //break if white has something better
                    {
                        Recorder?.Cut(alpha, beta); // [search viewer]
                        break;
                    }
                }
            }
        }

        return bestScore;
    }

    public Move ChooseMove(Position position)
    {
        var moves = position.GetLegalMoves();
        var sideToMove = position.SideToMove;

        List<Move> bestMoves = new List<Move>();
        int bestScore;
        
        if (sideToMove == Color.White)
        {
            bestScore = int.MinValue;
        }
        else
        {
            bestScore = int.MaxValue;
        }

        Recorder?.Begin(position); // [search viewer]

        foreach (Move move in moves)
        {
            int score = 0;
            
            Recorder?.Enter(move, int.MinValue, int.MaxValue); // [search viewer]
            position.MakeMove(move);
            
            if (position.IsCheckmate) //check for checkmate
            {
                if (sideToMove == Color.White)
                {
                    score = 100000;
                }
                else
                {
                    score = -100000;
                }
            }
            else if (position.IsStalemate) //check for stalemate
            {
                score = 0;
            }
            else //otherwise just evaluate normally
            {
                score = Minimax(position, Depth - 1, int.MinValue, int.MaxValue);
            }
            Recorder?.Leave(score); // [search viewer]
            
            //now add equal move to list or clear the list and add the better move
            
            if (sideToMove == Color.White)
            {
                if (score == bestScore)
                {
                    bestMoves.Add(move);
                }
                else if (score > bestScore)
                {
                    bestMoves.Clear();
                    bestMoves.Add(move);

                    bestScore = score; // for future move analysis - new benchmark
                }
            }
            else
            {
                if (score == bestScore)
                {
                    bestMoves.Add(move);
                }
                else if (score < bestScore)
                {
                    bestMoves.Clear();
                    bestMoves.Add(move);

                    bestScore = score;
                }
            }

            position.UndoMove();
        }
        
        Move chosen = bestMoves[_random.Next(0, bestMoves.Count)];
        Recorder?.Chose(chosen); // [search viewer]
        return chosen;
        
    }
}