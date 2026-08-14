using System.Windows.Forms;
using System.Drawing;

namespace Sm3dwEditor;

/// <summary>Searchable list of every level in the StageData folder. Type to filter;
/// double-click or Enter to load. Known courses show a friendly name.</summary>
public sealed class LevelPicker : Form
{
    public string SelectedPath { get; private set; }

    readonly TextBox _search = new() { Dock = DockStyle.Top };
    readonly ListBox _list = new() { Dock = DockStyle.Fill, IntegralHeight = false };
    readonly List<Entry> _all = new();

    sealed record Entry(string Internal, string Path, string Friendly)
    {
        public string Label => Friendly != null ? $"{Friendly}   ({Internal})" : Internal;
        public string Haystack => (Friendly + " " + Internal).ToLowerInvariant();
    }

    // Internal stage file name -> official course name, extracted from the game's own
    // StageName.msbt (UsEn). Unmapped stages just show their internal name (still searchable).
    static readonly Dictionary<string, string> Friendly = new()
    {
        ["ArrangeBossParadeStage"] = "Boss Blitz",
        ["ArrangeChikaChikaBoomerangStage"] = "Blast Block Skyway",
        ["ArrangeChorobonTowerStage"] = "Floating Fuzzy Time Mine",
        ["ArrangeClimbMountainStage"] = "Spiky Mount Beanpole",
        ["ArrangeDokanAquariumStage"] = "Pipeline Boom Lagoon",
        ["ArrangeDonketsuArrowStepStage"] = "Broken Blue Bully Belt",
        ["ArrangeFireBrosFortressStage"] = "Faster Fort Fire Bros.",
        ["ArrangeFlipCircusStage"] = "Switch Shock Circus",
        ["ArrangeHexScrollStage"] = "Honeycomb Skyway",
        ["ArrangeJungleCruiseStage"] = "Deep-Black Jungle Drift",
        ["ArrangeKarakuriCastleStage"] = "Back to Hands-On Hall",
        ["ArrangeMysteryHouseEnemyStage"] = "Mystery House Brawl",
        ["ArrangeNeedleBridgeStage"] = "Spiky Spike Bridge Sneak",
        ["ArrangeNokonokoBeachStage"] = "Towering Sunshine Seaside",
        ["ArrangePipePackunDenStage"] = "Piranha Creeper Creek after Dark",
        ["ArrangeRotateFieldStage"] = "Night Falls on Really Rolling Hills",
        ["ArrangeSavannaRockStage"] = "Sprawling Savanna Rabbit Run",
        ["ArrangeShadowTunnelStage"] = "Trouble in Shadow-Play Alley",
        ["ArrangeTeresaConveorStage"] = "Shiftier Boo Mansion",
        ["ArrangeWeavingShipStage"] = "Gigantic Seasick Wreck",
        ["BlastSnowFieldStage"] = "Ty-Foo Flurries",
        ["BlockLandStage"] = "Super Block Land",
        ["BombCaveStage"] = "Bob-ombs Below",
        ["BombTankStage"] = "Bowser's Bob-omb Brigade",
        ["BossGorobonStage"] = "Lava Rock Lair",
        ["BossWackunFortressStage"] = "King Ka-thunk's Castle",
        ["BoxKillerStage"] = "Cosmic Cannon Cluster",
        ["ChampionshipStage"] = "Champion's Road",
        ["ChikaChikaBoomerangStage"] = "Beep Block Skyway",
        ["ChorobonTowerStage"] = "Fuzzy Time Mine",
        ["ClimbFortressStage"] = "Bullet Bill Base",
        ["ClimbMountainStage"] = "Mount Beanpole",
        ["ClimbWirenetStage"] = "Chain-Link Charge",
        ["CrawlerHillStage"] = "Ant Trooper Hill",
        ["DarkFlipPanelStage"] = "Switchblack Ruins",
        ["DarknessHauntedHouseStage"] = "A Beam in the Dark",
        ["DashRidgeStage"] = "Mount Must Dash",
        ["DokanAquariumStage"] = "Pipeline Lagoon",
        ["DonketsuArrowStepStage"] = "Boiling Blue Bully Belt",
        ["DoubleMarioFieldStage"] = "Double Cherry Pass",
        ["DownDesertStage"] = "Plessie's Dune Downhill",
        ["DownRiverStage"] = "Plessie's Plunging Falls",
        ["EchoRoadStage"] = "Footlight Lane",
        ["EnemyExpressStage"] = "The Bowser Express",
        ["EnterCatMarioStage"] = "Super Bell Hill",
        ["FireBrosFortressStage"] = "Fort Fire Bros.",
        ["FlipCircusStage"] = "Switch Scramble Circus",
        ["GabonMountainStage"] = "Spike's Lost City",
        ["GalaxyRoadStage"] = "Super Galaxy",
        ["GateKeeperBossBunretsuLv1Stage"] = "Motley Bossblob's Big Battle",
        ["GateKeeperBossBunretsuLv2Stage"] = "Motley Bossblob's Encore",
        ["GateKeeperBullLv1Stage"] = "Chargin' Chuck Blockade",
        ["GateKeeperBullLv2Stage"] = "Chargin' Chuck Blockade Is Back",
        ["GateKeeperFireBrosLv1Stage"] = "Fire Bros. Hideout #1",
        ["GateKeeperFireBrosLv2Stage"] = "Fire Bros. Hideout #2",
        ["GateKeeperFireBrosLv3Stage"] = "Fire Bros. Hideout #3",
        ["GateKeeperFireBrosLv4Stage"] = "Fire Bros. Hideout #4",
        ["GateKeeperGorobonLv1Stage"] = "Brolder Blockade",
        ["GateKeeperGorobonLv2Stage"] = "Brolder Blockade Is Back",
        ["GateKeeperKameckLv1Stage"] = "Magikoopa Blockade",
        ["GateKeeperKuribonLv1Stage"] = "Big Galoomba Blockade",
        ["GateKeeperKyupponLv1Stage"] = "Prince Bully Blockade",
        ["GateKeeperKyupponLv2Stage"] = "Prince Bully Blockade Is Back",
        ["GateKeeperTentackLv1Stage"] = "A Banquet with Hisstocrat",
        ["GateKeeperTentackLv2Stage"] = "Hisstocrat Returns",
        ["GearSweetsStage"] = "Cookie Cogworks",
        ["GiantUnderGroundStage"] = "Gargantuan Grotto",
        ["GoalPoleRunawayStage"] = "The Great Goal Pole",
        ["GotogotonValleyStage"] = "Grumblump Inferno",
        ["HexScrollStage"] = "Honeycomb Starway",
        ["JumpFlipSweetsStage"] = "Cakewalk Flip",
        ["JungleCruiseStage"] = "Deep Jungle Drift",
        ["KarakuriCastleStage"] = "Hands-On Hall",
        ["KillerExpressStage"] = "The Bullet Bill Express",
        ["KillerTankStage"] = "Bowser's Bullet Bill Brigade",
        ["KinopioBrigadeConveyorStage"] = "Captain Toad Gets Thwomped",
        ["KinopioBrigadeInfernoStage"] = "Captain Toad's Fiery Finale",
        ["KinopioBrigadeRotateRoomStage"] = "Captain Toad Takes a Spin",
        ["KinopioBrigadeTentenStage"] = "Captain Toad Goes Forth",
        ["KinopioBrigadeTeresaStage"] = "Captain Toad Plays Peek-a-Boo",
        ["KinopioBrigadeWaterStage"] = "Captain Toad Makes a Splash",
        ["KoopaChaseLv1Stage"] = "Bowser's Highway Showdown",
        ["KoopaChaseLv2Stage"] = "Bowser's Lava Lake Keep",
        ["KoopaLastStage"] = "The Great Tower of Bowser Land",
        ["MysteryHouseBallStage"] = "Mystery House Throwdown",
        ["MysteryHouseClimbStage"] = "Mystery House Claw Climb",
        ["MysteryHouseDashStage"] = "Mystery House Mad Dash",
        ["MysteryHouseEnemyStage"] = "Mystery House Melee",
        ["MysteryHouseMaxStage"] = "Mystery House Marathon",
        ["NeedleBridgeStage"] = "Spiky Spike Bridge",
        ["NokonokoBeachStage"] = "Sunshine Seaside",
        ["NokonokoCaveStage"] = "Koopa Troopa Cave",
        ["PipePackunDenStage"] = "Piranha Creeper Creek",
        ["RagingMagmaStage"] = "Simmering Lava Lake",
        ["RainbowRoadStage"] = "Rainbow Run",
        ["RotateFieldStage"] = "Really Rolling Hills",
        ["RouteDokanTourStage"] = "Clear Pipe Cruise",
        ["SavannaRockStage"] = "Sprawling Savanna",
        ["ShadowTunnelStage"] = "Shadow-Play Alley",
        ["ShortAmidaStage"] = "Red-Hot Run",
        ["ShortGardenStage"] = "Pretty Plaza Panic",
        ["ShortMultiLiftStage"] = "Backstreet Bustle",
        ["SideWaveDesertStage"] = "Conkdor Canyon",
        ["SneakingLightStage"] = "Searchlight Sneak",
        ["SnowBallParkStage"] = "Snowball Park",
        ["SwingCircusStage"] = "Tricky Trapeze Theater",
        ["SyumockSpotStage"] = "Rammerhead Reef",
        ["TerenFogStage"] = "Peepa's Fog Bog",
        ["TeresaConveyorStage"] = "Shifty Boo Mansion",
        ["TouchAndMikeStage"] = "Puffprod Peaks",
        ["TrampolineHighlandStage"] = "Big Bounce Byway",
        ["TruckWaterfallStage"] = "Switchboard Falls",
        ["WaterElevatorCaveStage"] = "Deepwater Dungeon",
        ["WeavingShipStage"] = "Spooky Seasick Wreck",
        ["WheelCanyonStage"] = "Rolling Ride Run",
        ["ZigzagBuildingStage"] = "Trick Trap Tower",
    };

    public LevelPicker(string stageDir)
    {
        Text = "Levels";
        Width = 560; Height = 640;
        StartPosition = FormStartPosition.CenterParent;
        BackColor = Color.FromArgb(32, 34, 40);

        var hint = new Label
        {
            Dock = DockStyle.Top, AutoSize = false, Height = 22, ForeColor = Color.Gainsboro,
            Text = "Type to filter — Enter or double-click to load"
        };

        _search.TextChanged += (_, _) => ApplyFilter();
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Down && _list.Items.Count > 0) { _list.Focus(); _list.SelectedIndex = 0; }
            if (e.KeyCode == Keys.Enter) { Accept(); e.Handled = true; }
        };
        _list.DoubleClick += (_, _) => Accept();
        _list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Enter) Accept(); };

        var count = new Label { Dock = DockStyle.Bottom, Height = 20, ForeColor = Color.Gray };

        try
        {
            foreach (var f in Directory.EnumerateFiles(stageDir, "*.szs"))
            {
                var name = Path.GetFileNameWithoutExtension(f);
                _all.Add(new Entry(name, f, Friendly.GetValueOrDefault(name)));
            }
        }
        catch { }

        // known-friendly first, then everything alphabetically
        _all.Sort((a, b) =>
        {
            bool fa = a.Friendly != null, fb = b.Friendly != null;
            if (fa != fb) return fb.CompareTo(fa);
            return string.Compare(a.Friendly ?? a.Internal, b.Friendly ?? b.Internal, StringComparison.OrdinalIgnoreCase);
        });

        count.Text = $"{_all.Count} levels";
        Controls.Add(_list);
        Controls.Add(_search);
        Controls.Add(hint);
        Controls.Add(count);
        ApplyFilter();
    }

    void ApplyFilter()
    {
        string q = _search.Text.Trim().ToLowerInvariant();
        _list.BeginUpdate();
        _list.Items.Clear();
        foreach (var e in _all)
            if (q.Length == 0 || e.Haystack.Contains(q)) _list.Items.Add(e);
        _list.DisplayMember = nameof(Entry.Label);
        _list.EndUpdate();
        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
    }

    void Accept()
    {
        if (_list.SelectedItem is Entry e)
        {
            SelectedPath = e.Path;
            DialogResult = DialogResult.OK;
            Close();
        }
    }
}
