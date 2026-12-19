### Photon - A minimal web application to access data copied from a Proton database.

Requires an MSSQL database in EAV format, copied from a Proton system.
The importer that creates this copy is included in this repository, in the `ProtonImport` folder (see `ProtonImport/readme.md`). It was previously maintained separately at https://github.com/jamestattersall/Proton2Mssql.

This repository contains three projects, all built from `Photon.sln`:
- **Photon** - an html/javascript user interface viewed in a web browser, served by a .NET 11/Dapper web API.
- **ProtonImport** - a console application that reads a Proton database and copies its metadata and data into MSSQL.
- **DemoBuilder** - a console application that builds a small demonstration database with fake patients and a reduced set of screens, from a real copy's metadata (see `DemoBuilder/readme.md`).

### Installation
Requires .NET 11+.
Provide the connection string to the MSSQL database in appsettings.json.

The backend server includes its own web server (Kestrel) so can be run directly from the command line (Photon.exe) or indirectly through IIS.
If using IIS, create a new web site or application pointing to the Photon folder.
Ensure the application pool is set to use .NET 11 and has permission to access the MSSQL database.
If using the recommended in-process model, the app would need to be deployed without the single file option (single-file is not supported for in-process IIS).

#### Database access from a local IIS (development machine)
With `Integrated Security=True`, Photon connects to MSSQL as its process identity, not as the user logging in:
- run from Visual Studio or the command line: your own Windows account;
- under IIS: the application pool identity (on the live server, a gMSA).

By default a local application pool runs as **ApplicationPoolIdentity**, a virtual account. MSSQL sees it as `IIS APPPOOL\<AppPoolName>` when the SQL Server is on the same machine, or as the computer account `DOMAIN\COMPUTERNAME$` when it is on another server. That account has no rights in the Proton database until they are granted, so login fails with *"The SELECT permission was denied on the object 'UserStarters'"* even though the same build works from Visual Studio and on the live server.

On login, Photon's log (`Logs/api-log-<date>.txt`) records the account it connected as:
`Logged into database Proton on <server> for <user> as SQL login <login> (database user <user>).`
A database user of `guest` means the login has no user in the Proton database.

Either grant that account access (replace `IIS APPPOOL\Photon` with your application pool's name, or with `DOMAIN\COMPUTERNAME$` for a remote SQL Server):
```sql
USE master;
CREATE LOGIN [IIS APPPOOL\Photon] FROM WINDOWS;
USE Proton;
CREATE USER [IIS APPPOOL\Photon] FOR LOGIN [IIS APPPOOL\Photon];
ALTER ROLE db_datareader ADD MEMBER [IIS APPPOOL\Photon];
ALTER ROLE db_datawriter ADD MEMBER [IIS APPPOOL\Photon];   -- admin page and changing patient values
GRANT EXECUTE ON SCHEMA::dbo TO [IIS APPPOOL\Photon];       -- AttributeUse procedure
```
or, on a development machine only, set the application pool's identity to your own account (IIS Manager → Application Pools → the pool → Advanced Settings → Identity → Custom account). That account's stored password must then be updated whenever it changes.

The live server's gMSA needs the same database rights.

### Usage
The app layout (screen layout, captions, tables, fields, menus etc.) is informed by the metadata copied from Proton.
Authentication is via Windows authentication (optionally with a network username and password, checked against Active Directory), restricted to the roles listed in `AuthSettings:AllowedRoles` in appsettings.json. User permissions are then taken from the Proton database on submission of an existing Proton password.
After login, the user can view all data held in Proton, mostly with the same appearance and layout as in Proton itself. Fields and reports which depend on Quark (the reporting language built into Proton) are not accessible in Photon.
The app responds to the same keyboard inputs as Proton as well as mouse clicks.

In addition to the Proton UI, Photon displays a graph of any visible numerical data (by clicking on the field in default mode).
Advanced mode exposes controls to search for any field, expose configuration details and select an alternative user-defined index or entity type.

#### Changing patient values
Users holding one of the roles in `AuthSettings:EditRoles` (an array like `AdminRoles`; empty or missing: nobody) can change values, a row at a time. Everyone else can only view, and the server refuses changes from them.
```json
"AuthSettings": {
  "AllowedRoles": [ "AppEditors", "AppViewers" ],
  "EditRoles": [ "AppEditors" ]
}
```
- **Change** (a menu item with function 5, Change in the Advanced menu, or a screen's menu item with **Allow edits** ticked in the admin page, which is bit 32 of its Flags and opens the screen ready for changes) puts the screen in change mode. Click a row to change it, or **New row** to add one. A screen without dated rows (e.g. identity) has one row, which opens at once.
- Only values of the screen's own table can be changed; values from other tables and calculated (Quark) values stay as they are. Dates are typed as on screen (dd.mm.yyyy or dd.mm.yy; `t` for today), times as hh:mm (or PRE/POST), qualified numbers as e.g. `<5`.
- Lookups open a picker that suits their choices: a few short ones drop down as a plain list beside the value; up to 150 get a search box; more, or long names (e.g. Read-coded diagnoses), open a search across the screen that matches part of a name or the start of a code. Keys: Enter/Space/Down open it, typing searches, Up/Down and Enter choose, Delete clears, Esc closes.
- **Save** (Enter) checks that the row still holds what was shown when it was opened. If it has been changed (or moved) meanwhile, by another user say, nothing is saved and the screen reloads. Rows stay in date order, latest first, so a new row or a changed date may move the row; the page then shows where it went. **Delete row** removes the whole row, including any of its values that the screen doesn't show. Esc cancels the row, then leaves change mode.
- Each change is logged with the user, table, row and attribute Ids (not the values). The search indexes (patient names, numbers) are not updated when the values they come from change.

#### Admin page (metadata)
Users holding one of the roles in `AuthSettings:AdminRoles` see an **Admin** link at the foot of the main page. It opens the admin page (`admin.html`), where the metadata that shapes the screens can be created, changed and deleted: entity types, index types, tables, attributes, views (with their attributes and captions), lookup types, lookups and menus (with their items). Data types can only be viewed.
- Pick a table on the left, search its list and click a row to edit it. Fields that hold another row's Id show that row's name, with a **Find** button to search for it. Rows listed under a row (a view's attributes, a menu's items) open the same way, and **Add** creates one.
- A view's editor shows its layout on Proton's 80x20 character grid: drag a caption or an attribute to move it, which saves its new position.
- A menu item's **Allow edits** checkbox (bit 32 of its Flags) makes a screen item open its screen ready for changes (see *Changing patient values*). The item list's **Edits** column shows which items have it.
- Links are checked on save, and a row that something else still uses (a lookup type with lookups, a view on an entity type's ID line, ...) can't be deleted; the page says what uses it. Deleting a view or a menu deletes its attributes and captions, or its items, too.
- Changes are written to the database straight away. ProtonImport's *load/update metadata* re-syncs these tables from Proton, so it overwrites edits made here.

### Demonstration
DemoBuilder (see `DemoBuilder/readme.md`) builds a demonstration database with fictional patients, or a single HTML file (`Output=Html`) that runs from disk in a browser with no server, database or Windows login (the Proton password is `demo`). The single-file demo is the full Photon page:
- patient values can be changed row by row, as above;
- the **Admin** link opens the admin page over the main page, where screens, attributes, lookups and menus (e.g. a menu item's *Allow edits*) can be changed with the same checks. **Back to Photon** shows the changes on the screens.

Changes made in the single-file demo, to values or metadata, last until the page is reloaded: the file itself never changes.
