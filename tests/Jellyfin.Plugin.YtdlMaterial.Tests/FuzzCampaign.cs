using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Jellyfin.Plugin.YtdlMaterial.Tests;

/// <summary>
/// Bounded, seeded mutations, with the input that broke an invariant saved for replay.
/// </summary>
/// <remarks>
/// <c>FUZZ_SEED</c> and <c>FUZZ_ITERATIONS</c> choose the campaign; the same pair replays
/// it exactly. A plain <c>dotnet test</c> runs a short fixed campaign, so every build still
/// exercises the known attacks at the front of each corpus. On failure the input, seed and
/// iteration are written to <c>FUZZ_ARTIFACTS</c> (default <c>artifacts/fuzz</c>).
/// </remarks>
internal sealed class FuzzCampaign(ITestOutputHelper output)
{
    private readonly int _seed = Setting("FUZZ_SEED", 7331, 0, int.MaxValue);
    private readonly int _iterations = Setting("FUZZ_ITERATIONS", 64, 1, 100_000);

    public Task Run<T>(string target, Func<Random, int, T> generate, Action<T> check)
        => Run(target, generate, input =>
        {
            check(input);
            return Task.CompletedTask;
        });

    public async Task Run<T>(string target, Func<Random, int, T> generate, Func<T, Task> check)
    {
        output.WriteLine($"{target}: FUZZ_SEED={_seed} FUZZ_ITERATIONS={_iterations}");
        var random = new Random(_seed);
        for (var iteration = 0; iteration < _iterations; iteration++)
        {
            var input = generate(random, iteration);
            try
            {
                await check(input).ConfigureAwait(false);
            }
            catch (Exception error)
            {
                var directory = Environment.GetEnvironmentVariable("FUZZ_ARTIFACTS") ?? "artifacts/fuzz";
                Directory.CreateDirectory(directory);
                var path = Path.GetFullPath(Path.Join(directory, target + ".json"));
                await File.WriteAllTextAsync(path, JsonSerializer.Serialize(new
                {
                    Target = target,
                    Seed = _seed,
                    Iteration = iteration,
                    Iterations = _iterations,
                    Input = input,
                    Error = error.ToString(),
                }, new JsonSerializerOptions { WriteIndented = true })).ConfigureAwait(false);
                output.WriteLine($"Failure at iteration {iteration}; input saved to {path}");
                throw;
            }
        }
    }

    private static int Setting(string name, int fallback, int minimum, int maximum)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (value is null)
        {
            return fallback;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var result) || result < minimum || result > maximum)
        {
            throw new ArgumentException($"{name} must be an integer from {minimum} to {maximum}.");
        }

        return result;
    }
}

/// <summary>
/// Known attacks, and the mutations that grow new inputs from them.
/// </summary>
internal static class FuzzInputs
{
    /// <summary>Text that ends, hides or escapes something, wherever it lands.</summary>
    public static readonly string[] Attacks =
    [
        "", " ", "\0", "\n", "\r\nforged entry", "\u0085", "\u2028", "\u2029", "\u202e", "\u200b", "\ufeff",
        "\u001b[31m", "\U0001F600", "\U000E0001", "\U000E0041\U000E0042", "\ud800", "\udc00", "用户",
        ".", "..", "../", "..\\", "/", "//", "%2e%2e%2f", "%2f", "%5c", "%00", "%", "?", "#", "&", "=", ";", "@", ":",
        "http://evil.test/", "//evil.test/x", "@evil.test", "'\"<script>", "0", "-1", "+1", "0x1", "2147483648", "1e3",
        "00000000-0000-0000-0000-000000000000", new('A', 22), new('x', 300),
    ];

    public static T Pick<T>(Random random, IReadOnlyList<T> items) => items[random.Next(items.Count)];

    /// <summary>One of the inputs that matter most, then an attack, then something grown from either.</summary>
    public static string Text(Random random, int iteration, params string[] seeds)
    {
        if (iteration < seeds.Length + Attacks.Length)
        {
            return iteration < seeds.Length ? seeds[iteration] : Attacks[iteration - seeds.Length];
        }

        return Mutate(random, Pick(random, random.Next(4) == 0 ? Attacks : seeds.Length == 0 ? Attacks : seeds));
    }

    /// <summary>A string with a few of its characters changed, dropped, repeated or joined by an attack.</summary>
    public static string Mutate(Random random, string input)
    {
        var text = new StringBuilder(input);
        for (var mutation = random.Next(1, 5); mutation > 0; mutation--)
        {
            var position = random.Next(text.Length + 1);
            switch (random.Next(5))
            {
                case 0 when position < text.Length:
                    text[position] ^= (char)(1 << random.Next(7));
                    break;
                case 1 when position < text.Length:
                    text.Remove(position, random.Next(1, Math.Min(8, text.Length - position) + 1));
                    break;
                case 2:
                    text.Insert(position, Pick(random, Attacks));
                    break;
                case 3:
                    // Any UTF-16 code unit, so lone surrogates and every kind of format character turn up.
                    text.Insert(position, (char)random.Next(0x10000));
                    break;
                default:
                    text.Insert(position, (char)random.Next(32, 127));
                    break;
            }
        }

        return text.Length > 4096 ? text.ToString(0, 4096) : text.ToString();
    }
}
