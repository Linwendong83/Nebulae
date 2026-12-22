using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using NebulaeModel.Networking;
using NebulaeModel.Logger;

namespace NebulaeWorld.Planet;

/// <summary>Main-thread requests share the game's existing background terrain/model loader.</summary>
internal sealed class HostPlanetPreparation
{
    private sealed class Request
    {
        public PlanetData Planet;
        public bool WasWanted;
        public long Started;
        public readonly HashSet<INebulaeConnection> Prefetchers = new();
        public readonly Dictionary<INebulaeConnection, (Action Ready, Action<Exception> Failed)> Waiters = new();
    }
    private readonly Dictionary<int, Request> requests = new();
    private readonly Dictionary<int, (PlanetData Planet, long LastAccess)> idleTerrainPlanets = new();
    private static readonly long IdleUnloadTicks = Stopwatch.Frequency * 120;
    private readonly Action<PlanetData> load;
    public HostPlanetPreparation(Action<PlanetData> load = null)
    { this.load = load ?? (planet => planet.Load()); }

    private void TrackTerrainPlanet(PlanetData planet)
    {
        if (planet == null || planet.factory != null || planet.star == GameMain.localStar)
        {
            if (planet != null) idleTerrainPlanets.Remove(planet.id);
            return;
        }
        idleTerrainPlanets[planet.id] = (planet, Stopwatch.GetTimestamp());
    }

    public void Prepare(PlanetData planet, INebulaeConnection connection)
    {
        if (planet == null) return;
        if (requests.TryGetValue(planet.id, out var existing))
        {
            existing.Prefetchers.Add(connection);
            return;
        }
        if (IsReady(planet)) return;
        var request = GetRequest(planet, out var created);
        request.Prefetchers.Add(connection);
        Start(request, created);
    }

    public void RequestFactory(PlanetData planet, INebulaeConnection connection, Action ready, Action<Exception> failed)
    {
        // Hosts retain terrain meshes after hiding remote planets. Re-entering one must not
        // regenerate that retained data (or replace data while an existing factory uses it).
        if (!requests.ContainsKey(planet.id) && IsReady(planet)) { ready(); return; }
        var request = GetRequest(planet, out var created);
        request.Prefetchers.Remove(connection);
        request.Waiters[connection] = (ready, failed);
        if (IsReady(planet)) Finish(request, null);
        else Start(request, created);
    }

    private Request GetRequest(PlanetData planet, out bool created)
    {
        created = !requests.TryGetValue(planet.id, out var request);
        if (created)
        {
            idleTerrainPlanets.Remove(planet.id);
            request = new Request { Planet = planet, WasWanted = planet.wanted, Started = Stopwatch.GetTimestamp() };
            requests.Add(planet.id, request);
        }
        return request;
    }

    private void Start(Request request, bool created)
    {
        try { if (created) load(request.Planet); }
        catch (Exception error) { Finish(request, error); }
    }

    public void Forget(INebulaeConnection connection)
    {
        foreach (var request in requests.Values.ToArray())
        {
            request.Waiters.Remove(connection);
            request.Prefetchers.Remove(connection);
            if (request.Waiters.Count == 0 && request.Prefetchers.Count == 0) Release(request);
        }
    }

    public void Update()
    {
        var now = Stopwatch.GetTimestamp();
        if (idleTerrainPlanets.Count > 0)
        {
            foreach (var pair in idleTerrainPlanets.ToArray())
            {
                var p = pair.Value.Planet;
                if (p == null || p.factory != null || p == GameMain.localPlanet || p.star == GameMain.localStar || requests.ContainsKey(p.id))
                {
                    idleTerrainPlanets.Remove(pair.Key);
                    continue;
                }
                if (p.wanted || p.loading) continue;
                if (!p.loaded && p.data == null)
                {
                    idleTerrainPlanets.Remove(pair.Key);
                    continue;
                }
                if (now - pair.Value.LastAccess >= IdleUnloadTicks)
                {
                    idleTerrainPlanets.Remove(pair.Key);
                    if (p.factory == null && !p.wanted && !p.loading && p != GameMain.localPlanet &&
                        p.star != GameMain.localStar && !requests.ContainsKey(p.id))
                        p.Unload();
                }
            }
        }
        if (requests.Count == 0) return;
        foreach (var request in requests.Values.ToArray())
        {
            if (now - request.Started > Stopwatch.Frequency * 120)
                Finish(request, new TimeoutException($"Terrain preparation timed out on planet {request.Planet.id}"));
            else if (IsReady(request.Planet)) Finish(request, null);
        }
    }

    internal static bool IsReady(PlanetData planet) => planet.data != null &&
        (planet.loaded || (!planet.loading && planet.factory != null && planet.meshes != null && planet.meshes.Length > 0 &&
                          planet.meshColliders != null && planet.meshes.All(mesh => !ReferenceEquals(mesh, null))));

    private void Finish(Request request, Exception error)
    {
        if (error != null)
            Diagnostics.Error("planet:prepare:" + request.Planet.id, () => $"[factory-load] host preparation failed planet={request.Planet.id} elapsed={(Stopwatch.GetTimestamp() - request.Started) / (double)Stopwatch.Frequency:F1}s loading={request.Planet.loading} loaded={request.Planet.loaded} wanted={request.Planet.wanted} waiters={request.Waiters.Count} prefetchers={request.Prefetchers.Count}", error);
        else Log.Debug($"[factory-load] host preparation ready planet={request.Planet.id} elapsed={(Stopwatch.GetTimestamp() - request.Started) / (double)Stopwatch.Frequency:F1}s waiters={request.Waiters.Count}");
        var waiters = request.Waiters.ToArray();
        request.Waiters.Clear();
        foreach (var waiter in waiters)
        {
            if (!waiter.Key.IsAlive) continue;
            try
            {
                if (error != null) waiter.Value.Failed(error);
                else waiter.Value.Ready();
            }
            catch (Exception failure) { waiter.Value.Failed(failure); }
        }
        if (error != null || request.Prefetchers.Count == 0) Release(request);
    }

    private void Release(Request request)
    {
        if (!requests.TryGetValue(request.Planet.id, out var current) || !ReferenceEquals(current, request)) return;
        requests.Remove(request.Planet.id);
        var planet = request.Planet;
        if (planet == null) return;
        if (request.WasWanted || GameMain.localStar == planet.star || planet == GameMain.localPlanet)
        {
            if (planet.factory != null || GameMain.localStar == planet.star || planet == GameMain.localPlanet)
                idleTerrainPlanets.Remove(planet.id);
            return;
        }
        // The background loader observes wanted before publishing its model. Cancelling
        // a prefetch must also release a request that has not finished generation yet.
        planet.wanted = false;
        if (planet.factory != null)
        {
            // Factory-owned terrain is never idle terrain and must never be unloaded.
            idleTerrainPlanets.Remove(planet.id);
            return;
        }
        if (!planet.loading)
        {
            idleTerrainPlanets.Remove(planet.id);
            if (planet != GameMain.localPlanet && planet.star != GameMain.localStar) planet.Unload();
        }
        else
        {
            // PlanetData.Unload() is a no-op while loading. The modeling abort cleanup resets
            // loading and releases the raw data/meshes once the native loader has stopped.
            TrackTerrainPlanet(planet);
        }
    }

    public void Clear()
    {
        foreach (var request in requests.Values.ToArray()) Release(request);
        idleTerrainPlanets.Clear();
    }
}
