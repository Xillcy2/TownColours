using System.Numerics;
using Meitou.Data;
using Meitou.Data.Fcs;
using Meitou.Data.Gameplay;
using Meitou.Data.World;
using Meitou.Simulation;
#if MEITOU_MODERN
using Meitou.Simulation.Population;
#endif

namespace TownColours;

/// <summary>What a town building is used for, by its residents. None: a home, a wall, a tower; left as it is.</summary>
public enum Role { None, Bar, Weapons, Armour, General, Food, Robotics, Medical, Books, Headquarters, Barracks, Drugs }

/// <summary>A town building with its role, for the colours and the F10 row.</summary>
public sealed record Placed(string Key, string Name, string Town, Vector3 Position, Role Role);

/// <summary>
/// Which building is what, from the game's own rules: every town's residents are housed as the game houses them (<see cref="ResidentHomes.Assign"/>, the rule the
/// population uses), then each building takes its role from the squads living in it: a bar (building designation 3, or a bar building), a shop by what its vendor
/// lists mostly stock, a faction headquarters (designation 8), a barracks or armoury (2, 5).
/// </summary>
public static class Roles
{
    const int DesignationShop = 1, DesignationBarracks = 2, DesignationBar = 3, DesignationArmoury = 5, DesignationHeadquarters = 8;

    /// <summary>Every town building with a role, by its key (the placement id the renderer draws its parts under).</summary>
    public static Dictionary<string, Placed> Build(PopulationData data)
    {
        var result = new Dictionary<string, Placed>(StringComparer.Ordinal);
        string? player = data.PlayerFaction >= 0 ? data.Factions[data.PlayerFaction].Id : null;
        foreach (var site in data.Sites)
        {
            if (site.Buildings.Count == 0) continue;
            var town = site.Town;
            int factionIndex = town.Faction is { } fid ? data.FactionIndex(fid) : -1;
            var faction = factionIndex >= 0 ? data.Factions[factionIndex] : null;
            List<(TownBuilding Building, SquadTemplate Template)> housed;
            try { housed = ResidentHomes.Assign(data.Db, town, faction, site.Buildings, player); }
            catch { continue; }
            foreach (var group in housed.GroupBy(h => h.Building.Key))
            {
                var building = group.First().Building;
                var role = Of(data.Db, group.Select(h => h.Template).ToList(), building.IsBar);
                if (role != Role.None) result[building.Key] = new Placed(building.Key, building.Name, town.Name, building.Position, role);
            }
        }
        return result;
    }

    /// <summary>The role of a building with these residents.</summary>
    public static Role Of(GameDatabase db, IReadOnlyList<SquadTemplate> residents, bool isBar)
    {
        if (isBar || residents.Any(t => t.BuildingDesignation == DesignationBar)) return Role.Bar;
        var shops = residents.Where(t => t.HasShop).ToList();
        if (shops.Count > 0) return ShopRole(db, shops.SelectMany(t => t.Vendors));
        if (residents.Any(t => t.BuildingDesignation == DesignationHeadquarters)) return Role.Headquarters;
        if (residents.Any(t => t.BuildingDesignation is DesignationBarracks or DesignationArmoury)) return Role.Barracks;
        if (residents.Any(t => t.BuildingDesignation == DesignationShop)) return Role.General;
        return Role.None;
    }

    /// <summary>The kind of shop: what its vendor lists hold most of (each list entry counts once); a draw or nothing reads as a general store.</summary>
    public static Role ShopRole(GameDatabase db, IEnumerable<RecordLink> vendorLists)
    {
        var counts = new Dictionary<Role, int>();
        void Add(Role role, int n) { if (n > 0) counts[role] = counts.GetValueOrDefault(role) + n; }
        foreach (var link in vendorLists)
        {
#if MEITOU_MODERN
            if (db.Find(link.Id) is not { Type: FcsRecordType.VendorList } list) continue;
#else
            if (db.Find(link.Id) is not { Type: FcsRecordType.VENDOR_LIST } list) continue;
#endif
            Add(Role.Weapons, list.GetReferences("weapons").Count + list.GetReferences("crossbows").Count);
            Add(Role.Armour, list.GetReferences("clothing").Count);
            Add(Role.Robotics, list.GetReferences("robotics").Count);
            Add(Role.Books, list.GetReferences("blueprints").Count + list.GetReferences("armour blueprints").Count
                + list.GetReferences("crossbow blueprints").Count + list.GetReferences("maps").Count);
            Add(Role.General, list.GetReferences("containers").Count);
            foreach (var item in list.GetReferences("items")) Add(ItemRole(db.Find(item.TargetStringId)), 1);
        }
        if (counts.Count == 0) return Role.General;
        int best = counts.Values.Max();
        var top = counts.Where(c => c.Value == best).Select(c => c.Key).ToList();
        return top.Count == 1 ? top[0] : Role.General;
    }

    /// <summary>
    /// An item's kind of shop, by its <c>item function</c>: 1-2 first aid and splints, 3 and 15 food, 8 rum and drugs (a shop of them is a drug and drink shop; a
    /// bar is known by its residents' designation), 11 blueprints, 12 robotics kits.
    /// </summary>
    static Role ItemRole(GameRecord? item) => item?.GetInt("item function") switch
    {
        1 or 2 => Role.Medical,
        3 or 15 => Role.Food,
        8 => Role.Drugs,
        11 => Role.Books,
        12 => Role.Robotics,
        _ => Role.General,
    };
}
