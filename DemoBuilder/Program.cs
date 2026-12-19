using System.Globalization;
using Microsoft.Data.SqlClient;
using Serilog;

namespace DemoBuilder;

/// <summary>
/// Builds a small demonstration Proton database: a few screens' metadata copied from a real
/// Proton copy (sanitized), a demo menu and user, and generated fake patients. See readme.md.
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        // letters and summaries are British English, whatever this machine's settings
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-GB");
        Log.Logger = new LoggerConfiguration().MinimumLevel.Information().WriteTo.Console().CreateLogger();
        try
        {
            var settings = DemoSettings.Load(args);
            var end = settings.EndDate ?? DateOnly.FromDateTime(DateTime.Today);
            var target = new TargetDatabase(settings.TargetConnectionString);
            string sourceDb = new SqlConnectionStringBuilder(settings.SourceConnectionString).InitialCatalog;

            Log.Information("Reading screen metadata from {Source}..", sourceDb);
            var meta = MetadataBuilder.Build(settings.SourceConnectionString, settings.DemoPassword);

            if (settings.IsHtml)
            {
                // one HTML file with the page and the data: the target database isn't touched
                Log.Information("Generating {Patients} patients, {Years} years to {End}, for {File}..",
                    settings.Patients, settings.Years, end, settings.HtmlFile);
                var html = new HtmlWriter(meta, settings.DemoPassword, settings.SourceConnectionString);
                foreach (var patient in new PatientGenerator(settings, end, meta).Generate()) html.Add(patient);
                html.Write(settings.HtmlFile);
                Log.Information("Open it in a browser. Proton password: {Password}", settings.DemoPassword);
                return 0;
            }

            target.Prepare();
            Log.Information("Writing metadata..");
            target.WriteMetadata(meta);

            Log.Information("Generating {Patients} patients, {Years} years to {End}..", settings.Patients, settings.Years, end);
            using (var sink = new ValueSink(settings.TargetConnectionString, meta))
            {
                foreach (var patient in new PatientGenerator(settings, end, meta).Generate()) sink.Add(patient);
            }

            target.WriteBuildInfo(settings, end, sourceDb);
            target.LogCounts();
            Log.Information("Demo database {Target} is ready. Proton password: {Password}",
                new SqlConnectionStringBuilder(settings.TargetConnectionString).InitialCatalog, settings.DemoPassword);
            return 0;
        }
        catch (Exception ex)
        {
            Log.Fatal(ex, "Demo build failed");
            return 1;
        }
        finally
        {
            Log.CloseAndFlush();
        }
    }
}
