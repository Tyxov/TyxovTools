namespace TyxovTools.Models;

/// <summary>
/// A game the user pinned to the Game Space grid.
///
/// Only two things are stored — what to call it and what to launch — so the
/// settings file stays readable by hand. Nothing else is cached: the icon is
/// re-read from the executable on load, and a game that has since been moved or
/// uninstalled simply shows as missing instead of breaking the list.
///
/// Both setters coerce null, so a hand-edited settings file cannot hand the UI
/// a null name or path.
/// </summary>
public sealed class GameEntry
{
    private string _name = "";
    private string _path = "";

    /// <summary>Display name shown on the tile.</summary>
    public string Name { get => _name; set => _name = value ?? ""; }

    /// <summary>Executable or shortcut to run. Empty entries are dropped on load.</summary>
    public string Path { get => _path; set => _path = value ?? ""; }

    public GameEntry() { }

    public GameEntry(string name, string path)
    {
        Name = name;
        Path = path;
    }

    public GameEntry Copy() => new(Name, Path);
}
