namespace Backend.Services;

// The names in use in one folder, handing out free ones. It remembers how far it has numbered each
// name, so many items with one name don't each try "(1)", "(2)", ... again. The names given out are
// the ones FileServices.GetUniqueName would give.
public sealed class NameSet(HashSet<string> taken)
{
    private readonly Dictionary<(string Name, bool IsDirectory), int> _numbered = new();

    // The name itself if free, else numbered ("report (1).pdf"); it counts as taken from now on
    public string Take(string name, bool isDirectory)
    {
        var key = (name, isDirectory);
        var from = _numbered.GetValueOrDefault(key, 1);
        var free = FileServices.GetUniqueName(name, isDirectory, taken, ref from);
        _numbered[key] = from;
        taken.Add(free);
        return free;
    }

    // Gives a name back
    public void Release(string name)
    {
        taken.Remove(name);
        _numbered.Clear(); // a number below a remembered one may be free again
    }
}
