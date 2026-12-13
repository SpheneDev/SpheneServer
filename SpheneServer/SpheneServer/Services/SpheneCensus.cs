using Sphene.API.Dto.User;
using Microsoft.VisualBasic.FileIO;
using Prometheus;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;

namespace SpheneServer.Services;

public class SpheneCensus : IHostedService
{
    private record CensusEntry(ushort WorldId, short Race, short Subrace, short Gender)
    {
        public static CensusEntry FromDto(CensusDataDto dto)
        {
            return new CensusEntry(dto.WorldId, dto.RaceId, dto.TribeId, dto.Gender);
        }
    }

    private readonly ConcurrentDictionary<string, CensusEntry> _censusEntries = new(StringComparer.Ordinal);
    private readonly Dictionary<short, string> _dcs = new();
    private readonly Dictionary<short, string> _gender = new();
    private readonly ILogger<SpheneCensus> _logger;
    private readonly Dictionary<short, string> _races = new();
    private readonly Dictionary<short, string> _tribes = new();
    private readonly Dictionary<ushort, (string, short)> _worlds = new();
    private Gauge? _gauge;

    public SpheneCensus(ILogger<SpheneCensus> logger)
    {
        _logger = logger;
    }

    private bool Initialized => _gauge != null;

    private static readonly string[] XivapiDataminingBranches = ["master", "main"];
    private static readonly string[] XivapiDataminingCsvDirectories = ["csv", "csv/en"];

    private static string BuildXivapiDataminingCsvUrl(string branch, string csvDirectory, string csvFileName)
    {
        return $"https://raw.githubusercontent.com/xivapi/ffxiv-datamining/{branch}/{csvDirectory}/{csvFileName}";
    }

    private async Task<string?> TryDownloadXivapiCsvAsync(HttpClient client, string csvFileName, CancellationToken cancellationToken)
    {
        HttpRequestException? lastHttpException = null;
        foreach (var branch in XivapiDataminingBranches)
        {
            foreach (var csvDirectory in XivapiDataminingCsvDirectories)
            {
                try
                {
                    var url = BuildXivapiDataminingCsvUrl(branch, csvDirectory, csvFileName);
                    return await client.GetStringAsync(url, cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    lastHttpException = ex;
                    if (ex.StatusCode == HttpStatusCode.NotFound)
                    {
                        continue;
                    }
                }
            }
        }

        if (lastHttpException != null)
        {
            _logger.LogWarning(lastHttpException, "Failed to download XIVAPI data ({file}) from any known location", csvFileName);
        }
        else
        {
            _logger.LogWarning("Failed to download XIVAPI data ({file}) from any known location", csvFileName);
        }

        return null;
    }

    public void ClearStatistics(string uid)
    {
        if (!Initialized) return;

        if (_censusEntries.Remove(uid, out var censusEntry))
        {
            ModifyGauge(censusEntry, increase: false);
        }
    }

    public void PublishStatistics(string uid, CensusDataDto? censusDataDto)
    {
        if (!Initialized || censusDataDto == null) return;

        var newEntry = CensusEntry.FromDto(censusDataDto);

        if (_censusEntries.TryGetValue(uid, out var entry))
        {
            if (entry != newEntry)
            {
                ModifyGauge(entry, increase: false);
                ModifyGauge(newEntry, increase: true);
                _censusEntries[uid] = newEntry;
            }
        }
        else
        {
            _censusEntries[uid] = newEntry;
            ModifyGauge(newEntry, increase: true);
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogDebug("Loading XIVAPI data");

        using HttpClient client = new HttpClient();

        Dictionary<ushort, short> worldDcs = new();

        try
        {
            var dcs = await TryDownloadXivapiCsvAsync(client, "WorldDCGroupType.csv", cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrEmpty(dcs))
            {
                _logger.LogWarning("Skipping census initialization: failed to download WorldDCGroupType.csv");
                return;
            }
        // dc: https://raw.githubusercontent.com/xivapi/ffxiv-datamining/master/csv/WorldDCGroupType.csv
        // id, name, region

        using var dcsReader = new StringReader(dcs);
        using var dcsParser = new TextFieldParser(dcsReader);
        dcsParser.Delimiters = [","];
        // read 3 lines and discard
        dcsParser.ReadLine(); dcsParser.ReadLine(); dcsParser.ReadLine();

        while (!dcsParser.EndOfData)
        {
            var fields = dcsParser.ReadFields();
            var id = short.Parse(fields[0], CultureInfo.InvariantCulture);
            var name = fields[1];
            if (string.IsNullOrEmpty(name) || id == 0) continue;
            _logger.LogDebug("DC: ID: {id}, Name: {name}", id, name);
            _dcs[id] = name;
        }

        var worlds = await TryDownloadXivapiCsvAsync(client, "World.csv", cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(worlds))
        {
            _logger.LogWarning("Skipping census initialization: failed to download World.csv");
            return;
        }
        // world: https://raw.githubusercontent.com/xivapi/ffxiv-datamining/master/csv/World.csv
        // id, internalname, name, region, usertype, datacenter, ispublic

        using var worldsReader = new StringReader(worlds);
        using var worldsParser = new TextFieldParser(worldsReader);
        worldsParser.Delimiters = [","];
        // read 3 lines and discard
        worldsParser.ReadLine(); worldsParser.ReadLine(); worldsParser.ReadLine();

        while (!worldsParser.EndOfData)
        {
            var fields = worldsParser.ReadFields();
            var id = ushort.Parse(fields[0], CultureInfo.InvariantCulture);
            var name = fields[1];
            var dc = short.Parse(fields[5], CultureInfo.InvariantCulture);
            var isPublic = bool.Parse(fields[6]);
            if (!_dcs.ContainsKey(dc) || !isPublic) continue;
            _worlds[id] = (name, dc);
            _logger.LogDebug("World: ID: {id}, Name: {name}, DC: {dc}", id, name, dc);
        }

        var races = await TryDownloadXivapiCsvAsync(client, "Race.csv", cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(races))
        {
            _logger.LogWarning("Skipping census initialization: failed to download Race.csv");
            return;
        }
        // race: https://raw.githubusercontent.com/xivapi/ffxiv-datamining/master/csv/Race.csv
        // id, masc name, fem name, other crap I don't care about

        using var raceReader = new StringReader(races);
        using var raceParser = new TextFieldParser(raceReader);
        raceParser.Delimiters = [","];
        // read 3 lines and discard
        raceParser.ReadLine(); raceParser.ReadLine(); raceParser.ReadLine();

        while (!raceParser.EndOfData)
        {
            var fields = raceParser.ReadFields();
            var id = short.Parse(fields[0], CultureInfo.InvariantCulture);
            var name = fields[1];
            if (string.IsNullOrEmpty(name) || id == 0) continue;
            _races[id] = name;
            _logger.LogDebug("Race: ID: {id}, Name: {name}", id, name);
        }

        var tribe = await TryDownloadXivapiCsvAsync(client, "Tribe.csv", cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(tribe))
        {
            _logger.LogWarning("Skipping census initialization: failed to download Tribe.csv");
            return;
        }
        // tribe: https://raw.githubusercontent.com/xivapi/ffxiv-datamining/master/csv/Tribe.csv
        // id masc name, fem name, other crap I don't care about

        using var tribeReader = new StringReader(tribe);
        using var tribeParser = new TextFieldParser(tribeReader);
        tribeParser.Delimiters = [","];
        // read 3 lines and discard
        tribeParser.ReadLine(); tribeParser.ReadLine(); tribeParser.ReadLine();

        while (!tribeParser.EndOfData)
        {
            var fields = tribeParser.ReadFields();
            var id = short.Parse(fields[0], CultureInfo.InvariantCulture);
            var name = fields[1];
            if (string.IsNullOrEmpty(name) || id == 0) continue;
            _tribes[id] = name;
            _logger.LogDebug("Tribe: ID: {id}, Name: {name}", id, name);
        }

        _gender[0] = "Male";
        _gender[1] = "Female";

        _gauge = Metrics.CreateGauge("sphene_census", "sphene informational census data", new[] { "dc", "world", "gender", "race", "subrace" });

        _logger.LogInformation("Census data loaded: {dcs} DCs, {worlds} worlds, {races} races, {tribes} tribes",
            _dcs.Count, _worlds.Count, _races.Count, _tribes.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Skipping census initialization due to startup error");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private void ModifyGauge(CensusEntry censusEntry, bool increase)
    {
        var subraceSuccess = _tribes.TryGetValue(censusEntry.Subrace, out var subrace);
        var raceSuccess = _races.TryGetValue(censusEntry.Race, out var race);
        var worldSuccess = _worlds.TryGetValue(censusEntry.WorldId, out var world);
        var genderSuccess = _gender.TryGetValue(censusEntry.Gender, out var gender);
        if (subraceSuccess && raceSuccess && worldSuccess && genderSuccess && _dcs.TryGetValue(world.Item2, out var dc))
        {
            if (increase)
                _gauge.WithLabels(dc, world.Item1, gender, race, subrace).Inc();
            else
                _gauge.WithLabels(dc, world.Item1, gender, race, subrace).Dec();
        }
    }
}
