namespace Backend.Services;

// The names in use in one folder, handing out free ones. It remembers how far it has numbered each
// name, so many items with one name don't each try "(1)", "(2)", ... again. The names given out are
// the ones FileServices.GetUniqueName would give.
public sealed class NameSet(HashSet<string> taken)
{
    // Remembered names are matched the way the taken ones are (ignoring case, usually)
    private readonly Dictionary<bool, Dictionary<string, int>> _numbered = new()
    {
        [false] = new(taken.Comparer),
        [true] = new(taken.Comparer)
    };

    // The name itself if free, else numbered ("report (1).pdf"); it counts as taken from now on
    public string Take(string name, bool isDirectory)
    {
        var numbered = _numbered[isDirectory];
        var from = numbered.GetValueOrDefault(name, 1);
        var free = FileServices.GetUniqueName(name, isDirectory, taken, ref from);
        numbered[name] = from;
        taken.Add(free);
        return free;
    }

    // Gives a name back
    public void Release(string name)
    {
        taken.Remove(name);
        // A number below a remembered one may be free again
        _numbered[false].Clear();
        _numbered[true].Clear();
    }
}
