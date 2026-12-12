using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;

namespace FitsCalibrator.Core.Pipeline;

public static class SolverNames
{
    public const string Astap = "ASTAP";
    public const string StarFix = "StarFix";
    public const string None = "None";

    public static string Other(string solver) => solver == StarFix ? Astap : StarFix;
}

/// <summary>Which solvers to use and how.</summary>
public sealed record SolverSetup(
    string Primary,          // SolverNames.Astap | SolverNames.StarFix
    string Fallback,         // SolverNames.None or the other solver
    string AstapExe,
    string StarFixDir,
    double SearchRadius,
    bool BlindRetry)
{
    public bool UsesAstap => Primary == SolverNames.Astap || Fallback == SolverNames.Astap;
    public bool UsesStarFix => Primary == SolverNames.StarFix || Fallback == SolverNames.StarFix;

    /// <summary>The attempts, in order. Quick directed searches come first; ASTAP's blind search,
    /// which takes minutes, is the last resort because it is the only one that can recover from a
    /// wrong header position.</summary>
    public IReadOnlyList<SolveAttempt> Attempts()
    {
        var list = new List<SolveAttempt>();
        void Add(string solver)
        {
            list.Add(solver == SolverNames.Astap ? SolveAttempt.AstapDirected : SolveAttempt.StarFix);
        }
        Add(Primary);
        if (Fallback != SolverNames.None && Fallback != Primary) Add(Fallback);
        if (BlindRetry && UsesAstap) list.Add(SolveAttempt.AstapBlind);
        return list;
    }

    public string Describe()
    {
        var parts = new List<string>();
        foreach (var a in Attempts()) parts.Add(Label(a));
        return string.Join(" → ", parts);
    }

    public static string Label(SolveAttempt a) => a switch
    {
        SolveAttempt.AstapDirected => "ASTAP",
        SolveAttempt.AstapBlind => "ASTAP blind search",
        _ => "StarFix",
    };
}

public enum SolveAttempt { AstapDirected, StarFix, AstapBlind }

/// <summary>Plate-solves one file in place, trying each configured attempt until one succeeds. On
/// success the header's RA/DEC are set to the solved field centre.</summary>
public static class PlateSolver
{
    public static async Task<bool> SolveAsync(string path, SolverSetup s, IActivityLog log)
    {
        var name = Path.GetFileName(path);
        var attempts = s.Attempts();
        for (int i = 0; i < attempts.Count; i++)
        {
            var a = attempts[i];
            bool solved; string detail;
            switch (a)
            {
                case SolveAttempt.StarFix:
                    (solved, detail) = await StarFixSolver.RunOnceAsync(s.StarFixDir, path, s.SearchRadius, log);
                    break;
                default:
                    bool blind = a == SolveAttempt.AstapBlind;
                    var (ok, stderr) = await AstapSolver.RunOnceAsync(s.AstapExe, path, s.SearchRadius, blind, log);
                    solved = ok;
                    detail = ok ? "" : (string.IsNullOrEmpty(stderr) ? "" : stderr.Length > 200 ? stderr[..200] : stderr);
                    break;
            }

            if (solved)
            {
                AstapSolver.SyncRaDecToSolution(path, log);
                log.Success($"Platesolved ({SolverSetup.Label(a)}) → {name}");
                if (a == SolveAttempt.StarFix && detail.Length > 0) log.Detail($"  StarFix: {detail}");
                return true;
            }

            var next = i + 1 < attempts.Count ? $" — trying {SolverSetup.Label(attempts[i + 1])}" : "";
            log.Detail($"  {SolverSetup.Label(a)} could not solve {name}{(detail.Length > 0 ? $" ({detail.Trim()})" : "")}{next}");
        }
        log.Warn($"Platesolve FAILED for {name} (tried {s.Describe()})");
        return false;
    }
}
