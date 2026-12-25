using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ProtoBuf;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.Server;
using Vintagestory.API.Util;

namespace VSGlobe;

[ProtoContract]
public class PlanetMapMessage
{
    /// <summary>See <see cref="KeptLand"/>. Nothing when the map isn't discovered any more.</summary>
    [ProtoMember(1)] public byte[] Picture;
    /// <summary>Only for the globes that stand in houses, the map stays as it was.</summary>
    [ProtoMember(2)] public bool ForGlobe;
    /// <summary>A sharp picture comes in pieces, so that it doesn't hold up everything else. All of one picture have the same number.</summary>
    [ProtoMember(3)] public int Number;
    [ProtoMember(4)] public int Piece;
    [ProtoMember(5)] public int Pieces;
}

/// <summary>A player has a globe in sight and wants to know what is on it.</summary>
[ProtoContract]
public class PlanetQuestion
{
}

/// <summary>A picture of the whole globe that was made before.</summary>
public class KeptLand : LandPicture
{
    /// <summary>In front of pictures of any other size than the usual one. What was made before version 0.11.1 can't begin like this.</summary>
    static readonly byte[] Mark = { (byte)'V', (byte)'S', (byte)'G', (byte)'2' };

    /// <summary>
    /// Red, then green, then blue, each as the difference with the pixel before it, which packs a lot smaller. Of green and blue only
    /// what isn't the same as in red is kept.
    /// </summary>
    public static byte[] Pack(LandPicture land)
    {
        int count = land.picture.Length;
        bool usual = land.Width == Usual;
        var plain = new byte[count * 3];
        Parallel.For(0, 3, part =>
        {
            int before = 0;
            for (int i = 0; i < count; i++)
            {
                int color = land.picture[i], value = color >> part * 8 & 255;
                if (!usual && part > 0) value -= color >> (part - 1) * 8 & 255;
                plain[part * count + i] = (byte)(value - before);
                before = value;
            }
        });
        using var to = new MemoryStream();
        if (usual)
        {
            using (var deflate = new DeflateStream(to, CompressionLevel.Optimal, true)) deflate.Write(plain);
            return to.ToArray();
        }
        to.Write(Mark);
        to.Write(BitConverter.GetBytes(land.Width));
        using (var brotli = new BrotliStream(to, CompressionLevel.Optimal, true)) brotli.Write(plain);
        return to.ToArray();
    }

    static int WidthOf(byte[] packed)
    {
        if (!packed.AsSpan().StartsWith(Mark)) return Usual;
        int width = BitConverter.ToInt32(packed, Mark.Length);
        return width is 2048 or 4096 ? width : throw new InvalidDataException("Not a picture of a planet");
    }

    public KeptLand(byte[] packed) : base(WidthOf(packed))
    {
        int count = picture.Length;
        bool usual = Width == Usual;
        var plain = new byte[count * 3];
        int start = usual ? 0 : Mark.Length + 4;
        var stream = new MemoryStream(packed, start, packed.Length - start);
        using (Stream from = usual ? new DeflateStream(stream, CompressionMode.Decompress) : new BrotliStream(stream, CompressionMode.Decompress)) from.ReadExactly(plain);
        int red = 0, green = 0, blue = 0;
        for (int i = 0; i < count; i++)
        {
            red += plain[i];
            green += plain[count + i];
            blue += plain[2 * count + i];
            int g = usual ? green : red + green, b = usual ? blue : g + blue;
            picture[i] = GlobePicture.Rgb(red & 255, g & 255, b & 255);
        }
    }

    /// <summary>The same land in the few brown colours that the game draws its map with.</summary>
    public KeptLand(LandPicture land) : base(land.Width)
    {
        Parallel.For(0, Height, y =>
        {
            for (int x = 0; x < Width; x++)
            {
                int at = y * Width + x, color = land.picture[at];
                if (land.IsWater(at))
                {
                    picture[at] = GlobePicture.Rgb(0xCC, 0xC8, 0x90);
                    continue;
                }
                bool shore = land.IsWater(y * Width + (x + 1 & Width - 1)) || land.IsWater(y * Width + (x - 1 & Width - 1))
                    || y > 0 && land.IsWater(at - Width) || y < Height - 1 && land.IsWater(at + Width);
                int r = color & 255, g = color >> 8 & 255, b = color >> 16 & 255;
                // Snow is nearly white, forests are dark green and deserts yellow
                float snow = (Math.Min(r, Math.Min(g, b)) - 150) / 60f, forest = (g - r) / 24f, desert = (r - b - 70) / 30f;
                int brown = GlobePicture.Mix(GlobePicture.Rgb(0xAC, 0x88, 0x58), GlobePicture.Rgb(0xC4, 0xA4, 0x68), desert);
                brown = GlobePicture.Mix(GlobePicture.Mix(brown, GlobePicture.Rgb(0x98, 0x84, 0x4C), forest), GlobePicture.Rgb(0xE0, 0xE0, 0xC0), snow);
                // The hills are in the picture as light and shade
                double light = 1 + 0.5 * (Brightness(color) / Math.Max(1, Around(land, x, y)) - 1);
                brown = GlobePicture.Rgb(Part((brown & 255) * light), Part((brown >> 8 & 255) * light), Part((brown >> 16 & 255) * light));
                picture[at] = shore ? GlobePicture.Mix(brown, GlobePicture.Rgb(0x48, 0x30, 0x18), 0.6f) : brown;
            }
        });
    }

    static double Brightness(int color) => (color & 255) * 0.3 + (color >> 8 & 255) * 0.6 + (color >> 16 & 255) * 0.1;

    /// <summary>How bright the land around here is.</summary>
    static double Around(LandPicture land, int x, int y)
    {
        int wide = land.Width, tall = land.Height, step = 2 * wide / Usual;
        double sum = 0;
        int count = 0;
        for (int dy = -2; dy <= 2; dy++)
        {
            for (int dx = -2; dx <= 2; dx++)
            {
                int at = Math.Clamp(y + dy * step, 0, tall - 1) * wide + (x + dx * step & wide - 1);
                if (land.IsWater(at)) continue;
                sum += Brightness(land.picture[at]);
                count++;
            }
        }
        return count == 0 ? 0 : sum / count;
    }
}

/// <summary>
/// For worlds where the map is discovered from the start. The server keeps the picture of the planet that the screen for new globes
/// shows, and gives it to everybody who joins. The maps draw it wherever a player hasn't been yet.
/// </summary>
public class DiscoveredMap : ModSystem
{
    public const string ConfigKey = "vsglobeDiscovered";
    const string DataKey = "vsglobeMap", Channel = "vsglobe-map";

    static DiscoveredMap server;
    /// <summary>From the screen for new globes, which comes before most of the world is set up.</summary>
    static LandPicture chosen;

    ICoreServerAPI sapi;
    IServerNetworkChannel toPlayers;
    byte[] packed;

    // ---- Client ----

    /// <summary>The whole planet, or null when places have to be discovered.</summary>
    public static LandPicture Land { get; private set; }

    public override void StartClientSide(ICoreClientAPI api)
    {
        Land = null;
        capi = api;
        toServer = api.Network.RegisterChannel(Channel).RegisterMessageType<PlanetMapMessage>().RegisterMessageType<PlanetQuestion>().SetMessageHandler<PlanetMapMessage>(Receive);
    }

    static ICoreClientAPI capi;
    /// <summary>What is here of the pictures that are on their way.</summary>
    readonly Dictionary<int, byte[][]> coming = new();
    /// <summary>Pictures are read one after the other on another thread, because a sharp one takes a moment.</summary>
    Task reading = Task.CompletedTask;

    void Receive(PlanetMapMessage message)
    {
        var packed = message.Picture;
        if (message.Pieces > 1)
        {
            if (packed == null || message.Pieces > 4096 || message.Piece < 0 || message.Piece >= message.Pieces) return;
            if (!coming.TryGetValue(message.Number, out var pieces) || pieces.Length != message.Pieces) coming[message.Number] = pieces = new byte[message.Pieces][];
            pieces[message.Piece] = packed;
            if (Array.IndexOf(pieces, null) >= 0) return;
            coming.Remove(message.Number);
            packed = pieces.SelectMany(piece => piece).ToArray();
        }
        var api = capi;
        reading = reading.ContinueWith(_ =>
        {
            LandPicture land = null;
            try { if (packed is { Length: > 0 }) land = new KeptLand(packed); }
            catch (Exception e)
            {
                api.Logger.Warning("[vsglobe] The picture of the planet can't be read: {0}", e);
                return;
            }
            api.Event.EnqueueMainThreadTask(() =>
            {
                if (capi != api) return;
                // The map is just as good for the globes
                if (message.ForGlobe || land != null) PlanetBall.Use(land);
                if (message.ForGlobe) return;
                Land = land;
                GlobeMap.Changed();
            }, "vsglobe-map");
        }, TaskScheduler.Default);
    }

    static IClientNetworkChannel toServer;

    /// <summary>The answer goes to <see cref="PlanetBall"/>.</summary>
    internal static void AskForGlobe()
    {
        if (toServer?.Connected == true) toServer.SendPacket(new PlanetQuestion());
    }

    // ---- Server ----

    /// <summary>Whether somebody has a globe, so that they get a better picture when there is one.</summary>
    bool asked;

    public override void StartServerSide(ICoreServerAPI api)
    {
        sapi = api;
        server = this;
        toPlayers = api.Network.RegisterChannel(Channel).RegisterMessageType<PlanetMapMessage>().RegisterMessageType<PlanetQuestion>().SetMessageHandler<PlanetQuestion>((player, _) =>
        {
            // Worlds from before the polar islands have another shape, and a guess would be wrong there
            if (!Globe.Enabled || !Globe.Islands) return;
            asked = true;
            void Answer()
            {
                if (server != this) return;
                Send(sharp ?? packed, true, player);
                Sharpen();
            }
            // Everybody gets the map then, which is the same picture. Whoever still asks has missed it
            if (On)
            {
                Send(sharp ?? Picture(), false, player);
                return;
            }
            if (sharp != null || Kept() != null)
            {
                Answer();
                return;
            }
            // Half a second of work, which nobody should notice
            var make = Guess();
            Task.Run(() =>
            {
                byte[] made;
                try { made = KeptLand.Pack(make()); }
                catch (Exception e)
                {
                    api.Logger.Warning("[vsglobe] There is no picture for the globe: {0}", e);
                    return;
                }
                api.Event.EnqueueMainThreadTask(() =>
                {
                    if (server != this) return;
                    if (Kept() == null) Keep(made);
                    Answer();
                }, "vsglobe-globe");
            });
        });
        api.Event.PlayerNowPlaying += player =>
        {
            if (!Globe.Enabled || !On) return;
            Send(sharp ?? Picture(), false, player);
            Sharpen();
        };
        api.Event.SaveGameLoaded += () =>
        {
            if (chosen != null) Keep(KeptLand.Pack(chosen));
            chosen = null;
        };
    }

    public override void Dispose()
    {
        if (sapi == null)
        {
            Land = null;
            capi = null;
        }
        else if (server == this) server = null;
    }

    bool On => sapi.WorldManager.SaveGame.WorldConfiguration.GetBool(ConfigKey);

    /// <summary>For a new world.</summary>
    public static void Use(ITreeAttribute config, LandPicture land)
    {
        config.SetBool(ConfigKey, true);
        chosen = land;
    }

    /// <summary>On another thread: the real land has been measured completely by now.</summary>
    public static void Better(LandPicture land)
    {
        if (server is not { } self)
        {
            chosen = land;
            return;
        }
        var packed = KeptLand.Pack(land);
        self.sapi.Event.EnqueueMainThreadTask(() =>
        {
            if (server != self) return;
            self.Keep(packed);
            // One straight from the seed is better still
            if (self.sharp != null && self.exact) return;
            self.sharp = null;
            self.SendToAll(self.packed);
            self.Sharpen();
        }, "vsglobe-map");
    }

    void Keep(byte[] picture)
    {
        packed = picture;
        sapi.WorldManager.SaveGame.StoreData(DataKey, packed);
    }

    byte[] Kept()
    {
        packed ??= sapi.WorldManager.SaveGame.GetData(DataKey);
        return packed is { Length: > 0 } ? packed : packed = null;
    }

    /// <summary>For when nobody has seen this world in the screen for new globes. The hills are only a guess then.</summary>
    Func<LandPicture> Guess(int width = LandPicture.Usual)
    {
        var config = sapi.WorldManager.SaveGame.WorldConfiguration;
        var look = GlobeLook.From(config) with { SeaLevel = config.GetInt(GlobeLook.SeaLevelKey) };
        int around = Globe.Period, seed = Versions.Seed(sapi), room = sapi.WorldManager.MapSizeY - sapi.World.SeaLevel;
        var planet = Planet.Current;
        return () => new ExampleLand(around, seed, look, planet, room, width);
    }

    byte[] Picture()
    {
        if (Kept() == null) Keep(KeptLand.Pack(Guess()()));
        return packed;
    }

    // ---- The same, but sharper ----

    const int PieceSize = 200_000, MostFiles = 30;
    int number;

    /// <summary>With as many pixels as a globe of this size deserves. It is only kept in a file next to the worlds, because it can always be made again.</summary>
    byte[] sharp;
    /// <summary>Whether that shows the real land, and not something made up between the pixels of the other one.</summary>
    bool exact;
    bool sharpening;

    /// <summary>The game itself needs most of the computer. Tests can use more.</summary>
    public static int Threads { get; set; } = Math.Clamp(Environment.ProcessorCount / 3, 1, 6);

    static string Folder => Path.Combine(GamePaths.DataPath, "ModData", "vsglobe", "maps");

    /// <summary>Someone who is still choosing what their new character looks like doesn't count as playing yet, but can already get the map.</summary>
    static bool IsHere(IServerPlayer player) => player.ConnectionState is EnumClientState.Connected or EnumClientState.Playing;

    void SendToAll(byte[] picture)
    {
        var players = sapi.World.AllOnlinePlayers.OfType<IServerPlayer>().Where(IsHere).ToArray();
        if (players.Length > 0 && (On || asked)) Send(picture, !On, players);
    }

    void Send(byte[] picture, bool forGlobe, params IServerPlayer[] players)
    {
        int pieces = (picture.Length + PieceSize - 1) / PieceSize, id = ++number;
        void Next(int piece)
        {
            // Somebody may have turned the map off by now
            if (server != this || !forGlobe && !On) return;
            var to = players.Where(IsHere).ToArray();
            if (to.Length == 0) return;
            int start = piece * PieceSize;
            var part = pieces == 1 ? picture : picture[start..Math.Min(picture.Length, start + PieceSize)];
            toPlayers.SendPacket(new PlanetMapMessage { Picture = part, ForGlobe = forGlobe, Number = id, Piece = piece, Pieces = pieces }, to);
            if (piece + 1 < pieces) sapi.Event.RegisterCallback(_ => Next(piece + 1), 50);
        }
        Next(0);
    }

    /// <summary>Makes the sharp picture on other threads, and gives it to everybody when it is ready.</summary>
    void Sharpen()
    {
        int around = Globe.Period, width = LandPicture.WidthFor(around);
        if (sharpening || sharp != null || width == LandPicture.Usual || !Globe.Islands || Kept() == null) return;
        sharpening = true;
        var api = sapi;
        var from = packed;
        QuickLand quick = null;
        if (Planet.Current == null)
        {
            try { quick = api.Event.GetRegisteredWorldGenHandlers("standard") is { } handler ? QuickLand.For(api, handler) : null; }
            catch (Exception e) { api.Logger.Warning("[vsglobe] The map can't show the real land here: {0}", e.Message); }
        }
        bool real = quick != null || Planet.Current != null;
        var guess = Guess(width);
        int seed = Versions.Seed(api), height = api.WorldManager.MapSizeY, threads = Threads;
        // Another picture to start from gives another one in the end
        var source = SHA256.HashData(real ? Encoding.UTF8.GetBytes($"{SharpVersion} {seed} {width} {height} {quick != null}") : from);
        string file = Path.Combine(Folder, api.WorldManager.SaveGame.SavegameIdentifier + ".map");
        var sketches = api.ModLoader.GetModSystem<FarSketch>();
        Task.Factory.StartNew(() =>
        {
            byte[] made = null;
            try
            {
                made = Read(file, source);
                if (made == null)
                {
                    var watch = Stopwatch.StartNew();
                    LandPicture land = quick != null ? around <= SeedLand.MostAround ? new SeedLand(quick, threads, height, () => Wait(sketches)) : around <= LandGrid.Biggest ? SeedLand.OfBigGlobe(quick, threads, height, () => Wait(sketches), seed) : guess() : real ? guess() : new SharperLand(new KeptLand(from), width, seed);
                    made = KeptLand.Pack(land);
                    api.Logger.Notification("[vsglobe] Made a map of the planet with {0} x {1} pixels in {2:0.0} s, {3} kB", width, width / 2, watch.Elapsed.TotalSeconds, made.Length / 1024);
                    Write(file, source, made);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e) { if (server == this) api.Logger.Warning("[vsglobe] There is no sharper map of the planet: {0}", e); }
            if (server != this) return;
            api.Event.EnqueueMainThreadTask(() =>
            {
                if (server != this) return;
                if (made == null) return;
                sharpening = false;
                // The real land was measured in the meantime
                if (!real && packed != from)
                {
                    Sharpen();
                    return;
                }
                (sharp, exact) = (made, real);
                SendToAll(sharp);
            }, "vsglobe-map");
        }, TaskCreationOptions.LongRunning);
    }

    /// <summary>Changes when the picture would look different.</summary>
    const int SharpVersion = 2;

    /// <summary>Far land is more urgent than the map.</summary>
    bool Wait(FarSketch sketches)
    {
        while (server == this && sketches?.Busy == true) Thread.Sleep(50);
        return server == this;
    }

    static byte[] Read(string file, byte[] source)
    {
        if (!File.Exists(file)) return null;
        var all = File.ReadAllBytes(file);
        if (!all.AsSpan().StartsWith(source)) return null;
        // So that it counts as used
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow);
        return all[source.Length..];
    }

    static void Write(string file, byte[] source, byte[] picture)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            string temporary = file + ".new";
            using (var to = File.Create(temporary))
            {
                to.Write(source);
                to.Write(picture);
            }
            File.Move(temporary, file, true);
            // Worlds get deleted, so only the ones that were played last stay
            foreach (var old in new DirectoryInfo(Folder).GetFiles("*.map").OrderByDescending(one => one.LastWriteTimeUtc).Skip(MostFiles)) old.Delete();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public static TextCommandResult Switch(ICoreServerAPI api, bool on)
    {
        if (server is not { } self || !Globe.Islands) return TextCommandResult.Success("This only works in globes with islands at the poles, so made with version 0.4.0 or newer.");
        api.WorldManager.SaveGame.WorldConfiguration.SetBool(ConfigKey, on);
        if (on)
        {
            self.SendToAll(self.sharp ?? self.Picture());
            self.Sharpen();
        }
        else self.toPlayers.BroadcastPacket(new PlanetMapMessage());
        return TextCommandResult.Success(on ? "The map now shows the whole planet." : "The map only shows where you have been.");
    }
}
