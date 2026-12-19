# DemoBuilder

Builds a small **demonstration Proton database** for Photon, with fake patients, from the metadata of a real Proton copy (made by ProtonImport).

The demo keeps only these screens, loosely based on the real ones:

| Menu | Screens (view Id) |
|---|---|
| Identity, Clinical ID | 1 IDENTITY, 3 CLINICAL IDENTITY (both trimmed), 128 ID line |
| Diagnoses | 900 DIAGNOSES (new: date, Read-coded diagnosis, comment) |
| Allergies | 551 ALLERGIES |
| Results | 513 U&E / LFT, 515 FBC |
| Clinic | 556 CLINIC ATTENDANCE, 517 VITAL SIGNS (BP, weight), 232 CLINIC LETTERS |
| Admissions | 803 ADMISSION RECORD, 801 DISCHARGE SUMMARY, 802 ALL DISCHARGE SUMMARIES |
| Dialysis | 600 HD TREATMENT PRESCRIPTION, 536 DIALYSIS SCHEDULE, 500 HAEMODIALYSIS RECORD, 599 DIALYSIS FLOW SHEET |
| Drugs | 558 DRUG PRESCRIPTION RECORD |

Screens with rows to page through bring up a `*Tabular retrieval` menu (Down/Up screen, Finished), as in Proton.

## What it copies, and what it doesn't

- **Read from the source:** only metadata tables (`Views`, `ViewAttributes`, `ViewCaptions`, `Attributes`, `Tables`, `Lookups`, `LookupTypes`, `DataTypes`, `EntityTypes`, `IndexTypes`). For the single-file demo's admin page, the column definitions of the admin page's tables are read from `INFORMATION_SCHEMA`. **No patient values, entities or indexes are read.**
- **Sanitized:** real hospitals, sites and organisations in lookup names, captions and comments become fictional ones (`Sanitizer.cs`). The build then checks every metadata text and **stops if a real place name or site code is left**. If you add screens, add any new names there.
- **Calculated (Quark) fields** are cleared: the demo has no procedures, so values are stored instead.
- **Menus and login** are new: one menu tree (`Screens.Menus`) and one user (`UserStarters`) whose Proton password is `DemoPassword`.

## Fake patients

A mixed renal unit: about half on haemodialysis throughout, some starting haemodialysis during the period, the rest in the kidney clinic only. Their course drives the data: falling eGFR and rising creatinine before dialysis, monthly bloods and three sessions a week on dialysis, clinic visits with BP, weight and a letter, admissions with discharge summaries, and drugs started and stopped to match.

- Names are common British names combined at random; addresses are invented towns in "Northshire".
- Postcodes use `ZZ99` (a pseudo-postcode); phone numbers are Ofcom's drama ranges (01632 960xxx, 07700 900xxx); NHS numbers start `999` (with a valid check digit).
- Letters and summaries end "(Fictional demonstration data)".
- The same `Seed`, `Patients`, `Years` and `EndDate` give the same database. Each patient has its own random sequence, so adding patients doesn't change the existing ones.

## Running it

```
dotnet build DemoBuilder/DemoBuilder.csproj
dotnet run --project DemoBuilder/DemoBuilder.csproj -- Patients=200
```

Settings come from `appsettings.json` beside the program, then `Name=value` arguments:

| Setting | Default | |
|---|---|---|
| `SourceConnectionString` | `.` / `proton` | The real Proton copy (read only). |
| `TargetConnectionString` | `.` / `ProtonDemo` | The demo database. Created if missing; emptied and rebuilt on each run. |
| `Patients` | 200 | |
| `Years` | 10 | History before `EndDate`. |
| `EndDate` | today | Last date with data, e.g. `EndDate=2026-12-31`. |
| `Seed` | 1 | |
| `DemoPassword` | `demo` | Proton password for the demo user (case-sensitive). |
| `Output` | `Database` | `Database`, or `Html` for the single-file demo (below). |
| `HtmlFile` | `demo.html` | Where `Output=Html` writes it. |

Example, with the server named explicitly:

```
dotnet run --project DemoBuilder/DemoBuilder.csproj -- "SourceConnectionString=Data Source=MYSERVER;Initial Catalog=proton;Integrated Security=True;Trust Server Certificate=True" "TargetConnectionString=Data Source=MYSERVER;Initial Catalog=ProtonDemo;Integrated Security=True;Trust Server Certificate=True" Patients=300
```

200 patients over 10 years make about 2.7 million values and take about a minute.

**Safety:** the target must not be the source database. An existing target is rebuilt only if DemoBuilder made it (it holds a `dbo.DemoBuildInfo` table recording each build) or it holds no patients. Otherwise the run stops without changing anything.

The schema comes from ProtonImport's EF model and `Sql/Schema.sql`, so the demo has the same tables and functions as a real import.

## Using and deploying the demo

Point Photon's `ConnectionStrings:default` at the demo database and log in with the demo password. Windows authentication and `AuthSettings:AllowedRoles` still apply as usual.

To deploy it elsewhere, copy the database, for example with a backup:

```sql
BACKUP DATABASE ProtonDemo TO DISK = N'C:\Backups\ProtonDemo.bak' WITH INIT, COMPRESSION;
-- on the other server: RESTORE DATABASE ProtonDemo FROM DISK = N'...\ProtonDemo.bak' WITH MOVE ...
```

Then give the web server's app pool identity access to it (see "Database access" in the main readme).

## Single-file demo (no server, no database)

```
dotnet run --project DemoBuilder/DemoBuilder.csproj -- Output=Html Patients=50
```

This writes one HTML file (`HtmlFile`, about 1.6 MB for 50 patients) that opens straight from disk in a current browser (Edge, Chrome or Firefox), with no Photon server, database, IIS or network. It still reads the screens' metadata from the source database, but writes nothing to the target.

- The page is Photon's own front end (`wwwroot/index.html`, `main.js`, `graphics.js`, `petite-vue.js`, the CSS), copied into DemoBuilder's output (`web/`) when DemoBuilder is built and inlined into the file, so rebuild DemoBuilder after changing the front end.
- `Web/demo-api.js` stands in for the server. `main.js` sends its requests to `window.photonApi` when it exists (`FetchWrapper` and `init`); otherwise the page is unchanged. Each endpoint mirrors the server code it replaces (`GetViewValues`, `GetEntityIdLine`, `NPages`, `DatedValues`, `Indexes`, `Lookups`, `AttributeConfig`, `AttributeUse`, `Menu`, `LongText`), which the comments name, so change both sides together.
- There is no Windows login: the login page shows only the Proton password, with a note of the demo password. Quark procedures don't run.
- Values can be changed as in Photon (Change on a screen's menu, or in the Advanced menu), with the same checks; `demo-api.js` applies the changes to the data in the page, so they last until the page is reloaded and the file itself never changes.
- The **Admin** link opens Photon's admin page over the main page, as in Photon: screens, attributes, lookups, menus (e.g. a menu item's *Allow edits*) and so on can be changed, with the same checks, and show on the screens on **Back to Photon**. Like value changes, they last until the page is reloaded. `demo-api.js` answers the `/Admin` requests; the admin page's tables and columns come from `AdminRepository.cs`, which DemoBuilder compiles, so the demo's admin page matches Photon's.
- The data (metadata, patients, indexes) is gzipped JSON in the page, unpacked by the browser (`DecompressionStream`). Most of the file is data: about 26 KB per patient.

## Changing the screens

Everything about the screens is in `Screens.cs`. Copied views can drop attributes and captions, or change their name and rows per page. Custom views have their own layout, and there are new tables and attributes, attribute changes and the menus. The generator (`PatientGenerator.cs`) fills attributes by their source Ids (`PatientData.cs`, classes `A` and `T`) and coded values by name, so a lookup name it can't find stops the build with a clear message.
