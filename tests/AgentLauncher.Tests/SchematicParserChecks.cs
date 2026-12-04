using System.Text;
using AgentLauncher.Core;
using AgentLauncher.Windows;

namespace AgentLauncher.Tests;

internal static class SchematicParserChecks
{
    public static void Run(Action<string, Action> test)
    {
        void Assert(bool condition, string message)
        {
            if (!condition)
                throw new Exception(message);
        }

        test("KiCad .kicad_net S-expression parsing and hardware pinout markdown", () =>
        {
            var kicadNet = """
            (export (version "E")
              (components
                (comp (ref "U1")
                  (value "STM32F407VET6")
                  (footprint "Package_QFP:LQFP-100_14x14mm_P0.5mm")
                  (fields
                    (field (name "PartNumber") "C123456")))
                (comp (ref "R1")
                  (value "10k")
                  (footprint "Resistor_SMD:R_0603_1608Metric")))
              (nets
                (net (code "1") (name "VCC_3V3")
                  (node (ref "U1") (pin "1") (pinfunction "VDD"))
                  (node (ref "R1") (pin "1")))
                (net (code "2") (name "GND")
                  (node (ref "U1") (pin "2") (pinfunction "VSS")))
                (net (code "3") (name "UART1_TX")
                  (node (ref "U1") (pin "68") (pinfunction "PA9"))
                  (node (ref "J2") (pin "2")))
                (net (code "4") (name "FLOATING_SIG")
                  (node (ref "U1") (pin "10") (pinfunction "PC0")))))
            """;

            var summary = SchematicParser.ParseContent(kicadNet, ".kicad_net");
            Assert(summary.SourceFormat == "kicad-net", $"Expected kicad-net, got {summary.SourceFormat}");
            Assert(summary.Components.Count == 2, $"Expected 2 components, got {summary.Components.Count}");
            Assert(summary.Components[0].Reference == "U1", "U1 ref");
            Assert(summary.Components[0].Value == "STM32F407VET6", "U1 value");
            Assert(summary.Components[0].PartNumber == "C123456", "U1 part number");
            Assert(summary.Nets.Count == 4, $"Expected 4 nets, got {summary.Nets.Count}");
            Assert(summary.PowerRails.Contains("VCC_3V3") && summary.PowerRails.Contains("GND"), "Power rails detected");
            Assert(summary.PotentialIssues.Count == 1 && summary.PotentialIssues[0].Contains("FLOATING_SIG"), "Floating net flagged");
            Assert(!summary.PotentialIssues.Any(i => i.Contains("GND")), "GND single pin should not be flagged");

            var md = summary.ToHardwarePinoutMarkdown();
            Assert(md.Contains("STM32F407VET6"), "Markdown contains MCU");
            Assert(md.Contains("UART1_TX: U1.PA9, J2.2"), "Markdown contains compact UART1_TX pinout");
            Assert(md.Contains("VCC_3V3"), "Markdown contains power rail");
        });

        test("EasyEDA JSON parsing supports components/nets and shape arrays", () =>
        {
            var easyEdaJson = """
            {
              "components": [
                { "ref": "U1", "value": "ESP32-S3", "footprint": "QFN-56", "lcsc": "C2913202" },
                { "ref": "C1", "value": "100nF", "footprint": "0402" }
              ],
              "nets": [
                { "name": "VCC_3V3", "nodes": ["U1.3V3", "C1.1"] },
                { "name": "IO_TEST", "nodes": [{ "ref": "U1", "pin": "GPIO4" }] }
              ]
            }
            """;

            var summary = SchematicParser.ParseContent(easyEdaJson, ".json");
            Assert(summary.SourceFormat == "easyeda-json", "Format should be easyeda-json");
            Assert(summary.Components.Count == 2, "2 components parsed");
            Assert(summary.Components[0].PartNumber == "C2913202", "LCSC part number parsed");
            Assert(summary.Nets.Count == 2, "2 nets parsed");
            Assert(summary.PowerRails.Contains("VCC_3V3"), "3V3 power rail detected");
            Assert(summary.PotentialIssues.Count == 1 && summary.PotentialIssues[0].Contains("IO_TEST"), "Floating IO_TEST flagged");

            var shapeJson = """
            {
              "shape": [
                "LIB~100~100~package`SOP-8`#@$T~P~100~100~0~#000000~Arial~~~~~comment~U2~1~start~gge1#@$T~N~100~120~0~#000000~Arial~~~~~comment~AMS1117-3.3~1~start~gge2",
                "N~100~100~0~#000000~5V~gge3"
              ]
            }
            """;

            var shapeSummary = SchematicParser.ParseContent(shapeJson, ".json");
            Assert(shapeSummary.Components.Any(c => c.Reference == "U2" && c.Value == "AMS1117-3.3"), "Shape LIB parsed");
            Assert(shapeSummary.PowerRails.Contains("5V"), "Shape 5V net parsed as power rail");
        });

        test("Eagle .sch XML parsing and XXE/DTD rejection", () =>
        {
            var eagleXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <eagle version="9.6.2">
              <drawing>
                <schematic>
                  <parts>
                    <part name="U1" library="stm32" deviceset="STM32F103C8T6" device="LQFP48" value="STM32F103C8T6">
                      <attribute name="MPN" value="STM32F103C8T6"/>
                    </part>
                    <part name="R1" library="rcl" deviceset="R-US_" device="R0603" value="4.7k"/>
                  </parts>
                  <sheets>
                    <sheet>
                      <nets>
                        <net name="VCC_5V">
                          <segment>
                            <pinref part="U1" gate="G$1" pin="VDD"/>
                            <pinref part="R1" gate="G$1" pin="1"/>
                          </segment>
                        </net>
                        <net name="I2C1_SCL">
                          <segment>
                            <pinref part="U1" gate="G$1" pin="PB6"/>
                            <pinref part="R1" gate="G$1" pin="2"/>
                          </segment>
                        </net>
                      </nets>
                    </sheet>
                  </sheets>
                </schematic>
              </drawing>
            </eagle>
            """;

            var summary = SchematicParser.ParseContent(eagleXml, ".sch");
            Assert(summary.SourceFormat == "eagle-xml", "Format should be eagle-xml");
            Assert(summary.Components.Count == 2, "2 Eagle parts parsed");
            Assert(summary.Components[0].PartNumber == "STM32F103C8T6", "Eagle MPN attribute parsed");
            Assert(summary.Nets.Count == 2, "2 Eagle nets parsed");
            Assert(summary.PowerRails.Contains("VCC_5V"), "Eagle 5V rail detected");

            var xxePayload = """
            <?xml version="1.0" encoding="utf-8"?>
            <!DOCTYPE eagle [
              <!ENTITY xxe SYSTEM "file:///etc/passwd">
            ]>
            <eagle><drawing><schematic><parts><part name="U1" value="&xxe;"/></parts></schematic></drawing></eagle>
            """;

            var rejected = false;
            try
            {
                SchematicParser.ParseContent(xxePayload, ".sch");
            }
            catch (InvalidDataException)
            {
                rejected = true;
            }
            Assert(rejected, "XXE/DTD payload must be rejected");
        });

        test("BOM CSV parsing and oversized/invalid file rejection", () =>
        {
            var csv = """
            Reference,Value,Footprint,MPN
            "U1","STM32F407VET6","LQFP-100","C12345"
            "R1, R2","10k","0603","C67890"
            """;

            var summary = SchematicParser.ParseContent(csv, ".csv");
            Assert(summary.SourceFormat == "bom-csv", "Format should be bom-csv");
            Assert(summary.Components.Count == 3, $"Expected 3 expanded BOM components, got {summary.Components.Count}");
            Assert(summary.Components[1].Reference == "R1" && summary.Components[2].Reference == "R2", "Grouped refs split");

            var tooLarge = new string('A', SchematicParser.MaxFileBytes + 128);
            var sizeRejected = false;
            try
            {
                SchematicParser.ParseContent(tooLarge, ".csv");
            }
            catch (InvalidDataException)
            {
                sizeRejected = true;
            }
            Assert(sizeRejected, "Oversized content (>16MB) must be rejected");

            var tempPath = Path.Combine(Path.GetTempPath(), $"AgentLauncher-test-bom-{Guid.NewGuid():N}.csv");
            try
            {
                File.WriteAllText(tempPath, csv, Encoding.UTF8);
                var fileSummary = SchematicParser.ParseFile(tempPath);
                Assert(fileSummary.Components.Count == 3, "ParseFile reads BOM CSV correctly");
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
        });

        test("KiCad .kicad_sch resolves wire-connected label to symbol pin", () =>
        {
            var kicadSch = """
            (kicad_sch (version 20230121)
              (lib_symbols
                (symbol "MCU:STM32"
                  (symbol "STM32_1_1"
                    (pin passive line (at 10 0 0) (length 2.54) (name "TX") (number "1"))
                  )
                )
              )
              (symbol (lib_id "MCU:STM32") (at 100 100 0)
                (property "Reference" "U1")
                (property "Value" "STM32G030")
                (pin "1" (uuid "fixture-pin-1"))
              )
              (wire (pts (xy 110 100) (xy 130 100)))
              (label "UART_TX" (at 130 100 0))
            )
            """;

            var summary = SchematicParser.ParseContent(kicadSch, ".kicad_sch");
            Assert(summary.Components.Any(c => c.Reference == "U1" && c.Value == "STM32G030"), "U1 parsed");
            var net = summary.Nets.FirstOrDefault(n => n.Name == "UART_TX");
            Assert(net is not null, "UART_TX net parsed");
            Assert(net!.Nodes.Contains("U1.1"), $"Expected U1.1 in net nodes, got: {string.Join(", ", net.Nodes)}");
            Assert(summary.PinConnections.Any(p => p.ComponentRef == "U1" && p.PinNumber == "1" && p.NetName == "UART_TX"), "PinConnection recorded");
        });
    }
}
