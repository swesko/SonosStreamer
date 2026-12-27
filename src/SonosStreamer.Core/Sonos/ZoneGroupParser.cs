using System.Net;
using System.Xml.Linq;

namespace SonosStreamer.Core.Sonos;

/// <summary>Reads Sonos' "ZoneGroupState" XML: which rooms exist and how they are grouped.</summary>
public static class ZoneGroupParser
{
    public static List<SonosGroup> Parse(string zoneGroupStateXml)
    {
        var doc = XDocument.Parse(zoneGroupStateXml);
        var groups = new List<SonosGroup>();

        foreach (var g in doc.Descendants().Where(e => e.Name.LocalName == "ZoneGroup"))
        {
            var coordinatorId = (string?)g.Attribute("Coordinator") ?? "";
            var members = new List<SonosPlayer>();
            foreach (var m in g.Elements().Where(e => e.Name.LocalName == "ZoneGroupMember"))
            {
                // Subwoofers and surround speakers are "invisible" members of a room: skip them.
                if ((string?)m.Attribute("Invisible") == "1") continue;
                var uuid = (string?)m.Attribute("UUID");
                var location = (string?)m.Attribute("Location");
                var name = (string?)m.Attribute("ZoneName") ?? "Sonos";
                if (uuid is null || location is null) continue;
                if (!Uri.TryCreate(location, UriKind.Absolute, out var loc) || !IPAddress.TryParse(loc.Host, out var ip)) continue;
                members.Add(new SonosPlayer(uuid, name, ip, loc.Port));
            }

            var coordinator = members.FirstOrDefault(m => m.Uuid == coordinatorId);
            if (coordinator is null) continue; // e.g. a group made only of a Boost/Bridge
            members.Sort((a, b) => a.Uuid == coordinatorId ? -1 : b.Uuid == coordinatorId ? 1 : string.Compare(a.RoomName, b.RoomName, StringComparison.CurrentCulture));
            groups.Add(new SonosGroup((string?)g.Attribute("ID") ?? coordinatorId, coordinator, members));
        }

        groups.Sort((a, b) => string.Compare(a.DisplayName, b.DisplayName, StringComparison.CurrentCulture));
        return groups;
    }
}
