using System;
using System.Collections.Generic;
using System.IO;

namespace STlauncher.Core.Storage;

/// <summary>Prepare on the destination volume. Preserve originals until every rename succeeds.</summary>
internal sealed class StagedFiles : IDisposable
{
    private readonly string _root;
    private readonly string _work;
    private bool _retain;

    public StagedFiles(string root)
    {
        _root = Path.GetFullPath(root);
        _work = Path.Combine(_root, ".staging-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Incoming);
    }

    public string Incoming => Path.Combine(_work, "new");

    public void Commit(IEnumerable<string> paths, IEnumerable<string>? removals = null, Action? publish = null)
    {
        var undo = new Stack<(string From, string To)>();
        void Rename(string from, string to)
        {
            Move(from, to);
            undo.Push((to, from));
        }

        var affected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Apply(string path, bool remove)
        {
            if (!RelativePath.IsSafe(path)) throw new InvalidDataException(path);
            var target = Path.GetFullPath(Path.Combine(_root, path));
            if (!affected.Add(target)) return;
            if (Directory.Exists(target) || File.Exists(target))
                Rename(target, Path.Combine(_work, "old", path));
            if (!remove) Rename(Path.Combine(Incoming, path), target);
        }

        try
        {
            foreach (var path in paths) Apply(path, false);
            if (removals != null)
                foreach (var path in removals) Apply(path, true);
            publish?.Invoke();
        }
        catch (Exception failure)
        {
            var errors = new List<Exception> { failure };
            while (undo.TryPop(out var move))
            {
                try { Move(move.From, move.To); }
                catch (Exception ex) { errors.Add(ex); }
            }
            if (errors.Count > 1)
            {
                _retain = true;
                throw new AggregateException($"Recovery files kept in {_work}", errors);
            }
            throw;
        }
    }

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    public void Dispose()
    {
        if (_retain) return;
        try { Directory.Delete(_work, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
