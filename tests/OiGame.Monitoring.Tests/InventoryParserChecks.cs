using System.Xml;
using OiGame.Monitoring;

internal static class InventoryParserChecks
{
    public static void Run(string fixture, HardwareInventory expected, Action<bool, string> check)
    {
        var withDtd = fixture.Replace("<Report>", "<!DOCTYPE Report [<!ELEMENT Report ANY>]><Report>");
        var actual = InventoryParser.Parse(withDtd);
        check(actual.Devices.Select(d => (d.SourceId, d.DisplayName)).SequenceEqual(expected.Devices.Select(d => (d.SourceId, d.DisplayName))),
            "Report with inline DTD preserves hardware identities");

        string Report(string description) => $"<HWiNFO64><COMPUTER><Property><Entry>Computer Brand Name</Entry><Description>{description}</Description></Property></COMPUTER></HWiNFO64>";
        string ComputerName(string document) => InventoryParser.Parse(document).Devices.Single(d => d.Kind == HardwareKind.Computer).DisplayName;
        var internalEntity = "<?xml version='1.0'?><!DOCTYPE HWiNFO64 [<!ELEMENT HWiNFO64 ANY><!ENTITY model 'Synthetic &#174;'>]>";
        check(ComputerName(internalEntity + Report("&model; &amp; &lt;测试&gt;")) == "Synthetic ® & <测试>",
            "Internal DTD entities and escaped hardware names are decoded");
        check(ComputerName("<!DOCTYPE HWiNFO64 SYSTEM 'https://example.invalid/hwinfo.dtd'>" + Report("Synthetic")) == "Synthetic",
            "External SYSTEM DTD is unnecessary for inventory parsing");
        check(ComputerName("<!DOCTYPE HWiNFO64 PUBLIC '-//OiGame//Synthetic Test//EN' 'https://example.invalid/hwinfo.dtd'>" + Report("Synthetic")) == "Synthetic",
            "External PUBLIC DTD is unnecessary for inventory parsing");

        var entityFile = Path.GetTempFileName();
        try
        {
            var uri = new Uri(entityFile).AbsoluteUri;
            File.WriteAllText(entityFile, "EXTERNAL_FILE_CONTENT_MUST_NOT_APPEAR");
            check(ComputerName($"<!DOCTYPE HWiNFO64 [<!ENTITY external SYSTEM '{uri}'>]>" + Report("before&external;after")) == "beforeafter",
                "External file entity is not read or expanded");
            File.WriteAllText(entityFile, "<!ENTITY external 'EXTERNAL_DTD_CONTENT_MUST_NOT_APPEAR'>");
            ThrowsXml($"<!DOCTYPE HWiNFO64 SYSTEM '{uri}'>" + Report("&external;"),
                "External DTD file cannot supply entity definitions");
            ThrowsXml($"<!DOCTYPE HWiNFO64 [<!ENTITY % include SYSTEM '{uri}'>%include;]>" + Report("&external;"),
                "External parameter entity cannot supply entity definitions");
        }
        finally { File.Delete(entityFile); }

        var entities = "<!ENTITY e0 '" + new string('x', 64) + "'>";
        for (var i = 1; i <= 4; i++)
            entities += $"<!ENTITY e{i} '{string.Concat(Enumerable.Repeat($"&e{i - 1};", 16))}'>";
        ThrowsXml("<!DOCTYPE HWiNFO64 [" + entities + "]>" + Report("&e4;"),
            "Excessive internal entity expansion hits its bounded quota", "MaxCharactersFromEntities");
        ThrowsXml(Report(new string('x', 16 * 1024 * 1024)),
            "Oversized XML still hits the document quota", "MaxCharactersInDocument");
        ThrowsXml("<!DOCTYPE HWiNFO64><HWiNFO64><COMPUTER></HWiNFO64>",
            "DTD support does not accept malformed XML");

        void ThrowsXml(string document, string name, string? expectedDetail = null)
        {
            try { InventoryParser.Parse(document); }
            catch (XmlException ex)
            {
                check(expectedDetail == null || ex.Message.Contains(expectedDetail, StringComparison.Ordinal), name);
                return;
            }
            throw new Exception("FAIL expected XML rejection: " + name);
        }
    }
}
