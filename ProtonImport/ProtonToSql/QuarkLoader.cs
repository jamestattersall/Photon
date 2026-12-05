using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using ProtonImport.Utilities;
using Serilog;

namespace ProtonImport.ProtonToSql
{
    /// <summary>
    /// Imports Quark procedure source files into the QuarkProcedures table.
    /// One file per procedure, named prog.### for Ids below 1000 (prog.123 = 123) and
    /// prog#.### above (prog1.234 = 1234): the digits before the dot are thousands.
    /// </summary>
    internal static partial class QuarkLoader
    {
        [GeneratedRegex(@"^prog(\d*)\.(\d{1,3})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex ProcedureFileName();

        /// <summary>Procedure Id for a Quark file name, or null if it isn't one.</summary>
        public static int? ProcedureId(string fileName)
        {
            Match m = ProcedureFileName().Match(fileName);
            if (!m.Success) return null;
            int thousands = m.Groups[1].Length == 0 ? 0 : int.Parse(m.Groups[1].Value);
            return thousands * 1000 + int.Parse(m.Groups[2].Value);
        }

        /// <summary>Quark files in the folder, by procedure Id. Duplicate Ids (e.g. prog.12 and prog.012) are logged and the first kept.</summary>
        public static SortedDictionary<int, string> FindProcedureFiles(string folder)
        {
            SortedDictionary<int, string> files = [];
            foreach (string path in Directory.EnumerateFiles(folder, "prog*.*").Order(StringComparer.OrdinalIgnoreCase))
            {
                int? id = ProcedureId(Path.GetFileName(path));
                if (id is null) continue;
                if (!files.TryAdd(id.Value, path))
                {
                    Log.Warning("Quark procedure {Id}: {File} ignored, already read from {First}", id, Path.GetFileName(path), Path.GetFileName(files[id.Value]));
                }
            }
            return files;
        }

        /// <summary>Replaces the contents of QuarkProcedures with the files in AppSettings.PathToQuarkFolder.</summary>
        public static void LoadQuarkProcedures()
        {
            string folder = ConfigurationManager.AppSettings.PathToQuarkFolder;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                Log.Error("Quark source files directory not found: ({Folder}). Set it in the settings menu.", folder);
                return;
            }
            if (!ConfigurationManager.AppSettings.TestConnection()) return;

            var files = FindProcedureFiles(folder);
            if (files.Count == 0)
            {
                Log.Error("No prog.### or prog#.### files found in {Folder}", folder);
                return;
            }

            DatabaseSchema.Apply();   // creates QuarkProcedures in a database that predates it

            DataTable dt = new();
            dt.Columns.Add("Id", typeof(int));
            dt.Columns.Add("Source", typeof(string));
            foreach (var (id, path) in files)
            {
                // Latin1 maps every byte to a character, so legacy files never fail to decode
                dt.Rows.Add(id, File.ReadAllText(path, Encoding.Latin1));
            }

            using SqlConnection cnn = new(ConfigurationManager.AppSettings.SQLConnectionString());
            cnn.Open();
            using SqlTransaction tx = cnn.BeginTransaction();
            using (SqlCommand delete = new("DELETE FROM dbo.QuarkProcedures", cnn, tx))
            {
                delete.ExecuteNonQuery();
            }
            using (SqlBulkCopy bulk = new(cnn, SqlBulkCopyOptions.Default, tx) { DestinationTableName = "dbo.QuarkProcedures" })
            {
                bulk.ColumnMappings.Add("Id", "Id");
                bulk.ColumnMappings.Add("Source", "Source");
                bulk.WriteToServer(dt);
            }
            tx.Commit();

            Log.Information("Imported {Count} Quark procedures from {Folder}", files.Count, folder);
        }
    }
}
