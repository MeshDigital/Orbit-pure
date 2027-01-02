using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SLSKDONET.Models.EditLab;

namespace SLSKDONET.Services.EditLab;

/// <summary>
/// The user's own blends, in one JSON file next to the Edit Lab's projects. A file that can't be
/// read makes every call throw, so saving never replaces blends it failed to load.
/// </summary>
public sealed class BlendRecipeStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public BlendRecipeStore(string rootDirectory) => _path = Path.Combine(rootDirectory, "blend-recipes.json");

    public async Task<IReadOnlyList<BlendRecipe>> LoadAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { return await ReadAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>Saves under the recipe's name, replacing the user's blend of that name (any case).</summary>
    public Task SaveAsync(BlendRecipe recipe)
    {
        if (string.IsNullOrWhiteSpace(recipe.Name)) throw new InvalidOperationException("Give the blend a name first.");
        if (IsBuiltIn(recipe.Name)) throw new InvalidOperationException($"\"{recipe.Name.Trim()}\" is a built-in blend. Pick another name.");
        return ChangeAsync(all =>
        {
            all.RemoveAll(r => SameName(r.Name, recipe.Name));
            all.Add(new BlendRecipe { Name = recipe.Name.Trim(), Description = recipe.Description, Moves = BlendRecipe.CompleteMoves(recipe.Moves) });
        });
    }

    public Task DeleteAsync(string name) => ChangeAsync(all => all.RemoveAll(r => SameName(r.Name, name)));

    public static bool IsBuiltIn(string name) => BlendRecipe.BuiltIn.Any(r => SameName(r.Name, name));

    private static bool SameName(string x, string y) => string.Equals(x.Trim(), y.Trim(), StringComparison.OrdinalIgnoreCase);

    private async Task ChangeAsync(Action<List<BlendRecipe>> change)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var all = await ReadAsync().ConfigureAwait(false);
            change(all);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var temp = _path + ".tmp";
            await File.WriteAllTextAsync(temp, JsonSerializer.Serialize(all, EditProjectStore.JsonOptions)).ConfigureAwait(false);
            File.Move(temp, _path, overwrite: true);
        }
        finally { _gate.Release(); }
    }

    private async Task<List<BlendRecipe>> ReadAsync()
    {
        if (!File.Exists(_path)) return new();
        try
        {
            var all = JsonSerializer.Deserialize<List<BlendRecipe>>(await File.ReadAllTextAsync(_path).ConfigureAwait(false), EditProjectStore.JsonOptions) ?? new();
            foreach (var r in all) r.Moves = BlendRecipe.CompleteMoves(r.Moves);
            return all.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Your saved blends couldn't be read ({_path}).", ex);
        }
    }
}
