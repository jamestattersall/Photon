### Photon - A minimal web application to access data copied from a Proton database.

Requires an MSSQL database in EAV format, copied from a Proton system.
The importer that creates this copy is included in this repository, in the `ProtonImport` folder (see `ProtonImport/readme.md`). It was previously maintained separately at https://github.com/jamestattersall/Proton2Mssql.

This repository contains two projects, both built from `Photon.sln`:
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
ALTER ROLE db_datawriter ADD MEMBER [IIS APPPOOL\Photon];   -- admin page and BatchStaging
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
