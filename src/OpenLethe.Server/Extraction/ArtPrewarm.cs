using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using OpenLethe.Data;
using OpenLethe.Server.Defaults;
using OpenLethe.Server.Handlers;

namespace OpenLethe.Server.Extraction;

/// <summary>
/// Decodes the pictures the save editor is going to ask for, before the browser asks for them.
///
/// Why this exists: the artwork route is a per-picture decode (open the bundle, find the texture,
/// DXT -> PNG), which costs ~0.2 s for an E.G.O CG and ~0.1 s for an identity card even after the
/// encoder was made fast. The panel opens 122 E.G.O cards and 197 identity cards at once, and the
/// server decodes two at a time, so a first visit used to spend a minute slowly filling the grid -
/// long enough that the front end's per-picture deadline turned the tail into text plates.
/// Prewarming pays that once, in the background, and turns every later visit into file reads.
///
/// Deliberate properties:
///   - it starts after a delay, so the server's own startup (and the game's) is not slowed down;
///   - it runs on a BelowNormal thread and yields while the browser is waiting for anything;
///   - it does nothing at all when the artwork source is `mirror`/`off`, where the cache is unused;
///   - it is a cache warmer, never a dependency: a failure only costs the next visit its decode.
///
/// Configuration: `ArtPrewarmDelaySeconds` (default 20, negative disables) and the existing
/// `ART_SOURCE` / `settings.json` artwork source.
/// </summary>
public sealed class ArtPrewarm(
    IServiceScopeFactory scopes,
    LocalPaths paths,
    IConfiguration cfg,
    ILogger<ArtPrewarm> logger) : BackgroundService
{
    private const int DefaultDelaySeconds = 20;

    /// <summary>One job per picture the panel can ask for: kind + id + variant.</summary>
    private readonly record struct Job(string Kind, long Id, string Variant);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            var delay = cfg.GetValue("ArtPrewarmDelaySeconds", DefaultDelaySeconds);
            if (delay < 0)
            {
                logger.LogInformation("artwork prewarm: disabled (ArtPrewarmDelaySeconds={Delay})", delay);
                return;
            }

            if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), stoppingToken);

            // This has to yield before any real work: StartAsync runs ExecuteAsync synchronously up
            // to its first await, so a prewarm that starts decoding immediately would hold the whole
            // host (Kestrel included) until the first picture is done - measured as a server that
            // took 65 s to answer /health.
            await Task.Yield();

            var source = ArtSettings.Load(paths);
            if (source is ArtSettings.Mirror or ArtSettings.Off)
            {
                logger.LogInformation("artwork prewarm: skipped, the artwork source is '{Source}'", source);
                return;
            }

            var stamp = ArtCache.EnsureFresh(paths, logger);

            // Pictures this machine could not produce last time (bundle never downloaded, or a mod
            // invented the id). Re-resolving them costs 1.8-4.8 s each - the first release of this
            // service spent 87 s per launch proving the same ten pictures were still missing.
            var misses = ArtCache.LoadMisses(paths, stamp);

            var jobs = await EnumerateJobsAsync(stoppingToken);
            if (jobs.Count == 0)
            {
                logger.LogInformation("artwork prewarm: nothing to warm (no identities or E.G.O to show)");
                return;
            }

            // Say how much is about to be checked (and how much is skipped by the negative cache)
            // before the first decode: a warm-up that takes minutes must be distinguishable from a
            // hung one in a support log, and this line is the only one until 25 pictures are done.
            logger.LogInformation(
                "artwork prewarm: {Total} picture(s) to check, {Known} known missing, {OnDisk} already on disk",
                jobs.Count,
                jobs.Count(job => misses.Contains(ArtCache.MissKey(job.Kind, job.Id, job.Variant))),
                jobs.Count(job => File.Exists(ArtCache.FileFor(paths, job.Kind, job.Id, job.Variant))));

            var clock = Stopwatch.StartNew();
            int decoded = 0, present = 0, missing = 0, known = 0, failed = 0;

            foreach (var job in jobs)
            {
                stoppingToken.ThrowIfCancellationRequested();

                if (File.Exists(ArtCache.FileFor(paths, job.Kind, job.Id, job.Variant)))
                {
                    present++;
                    continue;
                }

                var key = ArtCache.MissKey(job.Kind, job.Id, job.Variant);
                if (misses.Contains(key))
                {
                    known++;
                    continue;
                }

                // A browser waiting on a picture always wins: the prewarm is the only thing here
                // that can be late without anyone noticing.
                while (DashboardArtwork.UserWaiting && !stoppingToken.IsCancellationRequested)
                    await Task.Delay(200, stoppingToken);

                try
                {
                    var result = await Task.Run(
                        () => RunLowPriority(() => ArtworkExtractor.Extract(paths, job.Kind, job.Id, job.Variant)),
                        stoppingToken);

                    if (result is null)
                    {
                        // Not on this machine (the bundle was never downloaded): record it so the
                        // next launch does not pay for the same answer, and say where it is.
                        missing++;
                        misses.Add(key);
                        continue;
                    }

                    ArtCache.Write(paths, job.Kind, job.Id, job.Variant, result.Png);
                    decoded++;
                    misses.Remove(key);

                    // A full warm-up is a minute of work; say where it is, so a support log does not
                    // look like a hang.
                    if (decoded % 25 == 0)
                        logger.LogInformation("artwork prewarm: {Done} of {Total} picture(s) decoded",
                            decoded + present, jobs.Count);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed++;
                    logger.LogWarning("artwork prewarm: {Kind}/{Id} failed: {Type}: {Message}",
                        job.Kind, job.Id, ex.GetType().Name, ex.Message);
                }
            }

            ArtCache.SaveMisses(paths, stamp, misses);

            // The suffix is only there when it has something to say, so the line keeps its shape for
            // anything that already greps it.
            logger.LogInformation(
                "artwork prewarm: {Decoded} decoded, {Present} already cached, {Missing} not on this machine"
                + (known > 0 ? " ({Known} known, skipped)" : "")
                + ", {Failed} failed in {Seconds:F0}s",
                decoded, present, missing, known, failed, clock.Elapsed.TotalSeconds);
        }
        catch (OperationCanceledException)
        {
            // Shutting down: the cache keeps whatever it already has.
        }
    }

    /// <summary>
    /// Every picture the save editor can ask for, de-duplicated: the identities and E.G.O of the
    /// local account (the same derivation the dashboard routes use), with the panel's own variant
    /// rule.
    /// </summary>
    private async Task<List<Job>> EnumerateJobsAsync(CancellationToken ct)
    {
        Account? account = null;
        try
        {
            using var scope = scopes.CreateScope();
            account = await scope.ServiceProvider.GetRequiredService<AccountStore>().GetLocalAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No database yet (or a schema still migrating): the shipped defaults are a superset.
            logger.LogDebug("artwork prewarm: no account to read ({Type}: {Message}); using the shipped defaults",
                ex.GetType().Name, ex.Message);
        }

        var jobs = new HashSet<Job>();
        try
        {
            var identities = account is null
                ? DefaultData.GetFormattedPersonalities().Select(p => p.personality_id)
                : AccountDefaults.DerivePersonalities(account).Select(p => p.personality_id);

            foreach (var id in identities)
                jobs.Add(new Job("identities", id, VariantFor(id)));

            var egos = account is null
                ? DefaultData.GetFormattedEgos().Select(e => e.ego_id)
                : AccountDefaults.DeriveEgos(account).Select(e => e.ego_id);

            foreach (var id in egos)
                jobs.Add(new Job("egos", id, "normal"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("artwork prewarm: cannot enumerate the pictures: {Type}: {Message}",
                ex.GetType().Name, ex.Message);
        }

        return jobs.ToList();
    }

    /// <summary>
    /// The panel's rule (see `gacksungIllust` in app.js): only an identity whose id ends in 01 shows
    /// the pre-uptie art, every other one asks for the gacksung picture.
    /// </summary>
    internal static string VariantFor(long personalityId) => personalityId % 100 == 1 ? "normal" : "gacksung";

    /// <summary>
    /// Runs the CPU-heavy decode with the executing thread set to BelowNormal. The game is normally
    /// running on this machine, and a warm-up is the one job here that may be late: it must not make
    /// a battle stutter. (Setting the priority of the hosted service's own thread would do nothing -
    /// the decode runs on a thread-pool thread - hence the swap around the call itself.)
    /// </summary>
    private static T RunLowPriority<T>(Func<T> work)
    {
        var thread = Thread.CurrentThread;
        var previous = thread.Priority;
        thread.Priority = ThreadPriority.BelowNormal;
        try
        {
            return work();
        }
        finally
        {
            thread.Priority = previous;
        }
    }
}
