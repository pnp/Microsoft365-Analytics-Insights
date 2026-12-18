using Microsoft.VisualStudio.TestTools.UnitTesting;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace Tests.UnitTests
{
    [TestClass]
    public class CopilotLegacyTemplateSqlTests
    {
        [DataTestMethod]
        [DataRow("Copilot Activity Dashboard.pbit", "CopilotActivity", "activity.sql")]
        [DataRow("Copilot Agent Interactions.pbit", "Copilot Agents", "agents.sql")]
        [DataRow("Copilot Agent Interactions.pbit", "Copilot Chats", "chats.sql")]
        [DataRow("Copilot Agent Interactions.pbit", "Copilot Accessed Resource Lookups", "resources.sql")]
        public void Templates_EmbedTheExactSqlInAppliedAndSavedQueries(string template, string name, string source)
        {
            var root = CopilotHistoricalEvidenceTests.ReportDirectory();
            var expected = File.ReadAllText(Path.Combine(root, source)).Replace("\r\n", "\n").Trim();
            using (var zip = ZipFile.OpenRead(Path.Combine(root, template)))
            {
                var model = ReadJson(zip.GetEntry("DataModelSchema"));
                var table = model["model"]["tables"].Single(t => (string)t["name"] == name);
                var applied = table["partitions"].Single()["source"]["expression"].Values<string>();
                AssertSql(expected, applied, $"{name}: DataModelSchema");

                var unapplied = zip.GetEntry("UnappliedChanges");
                if (unapplied == null) return;
                var pending = ReadJson(unapplied)["queries"].SingleOrDefault(q => (string)q["name"] == name);
                if (pending == null) return;
                AssertSql(expected, pending["text"].Values<string>(), $"{name}: UnappliedChanges.text");

                var lastLoaded = (string)pending["lastLoadedAsTableFormulaText"];
                if (lastLoaded != null)
                {
                    var rootFormula = (string)JObject.Parse(lastLoaded)["RootFormulaText"];
                    AssertSql(expected, rootFormula.Split('\n'), $"{name}: UnappliedChanges.lastLoadedAsTableFormulaText");
                }
            }
        }

        private static JObject ReadJson(ZipArchiveEntry entry)
        {
            using (var reader = new StreamReader(entry.Open(), Encoding.Unicode))
                return JObject.Parse(reader.ReadToEnd());
        }

        private static void AssertSql(string expected, IEnumerable<string> formula, string location)
        {
            const string marker = "[Query=\"";
            var line = formula.Single(s => s.Contains(marker)).TrimEnd();
            var offset = line.IndexOf(marker, StringComparison.Ordinal) + marker.Length;
            var sql = line.Substring(offset, line.Length - offset - 3)
                .Replace("\"\"", "\"").Replace("#(cr)", "\r").Replace("#(lf)", "\n")
                .Replace("\r\n", "\n").Trim();
            Assert.AreEqual(expected, sql, location);
        }
    }
}
