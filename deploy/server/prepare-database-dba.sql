-- ONE-TIME setup by a SQL Server administrator (sysadmin) on SQLEXPRESS, e.g. in SSMS on the VM.
-- Needed because Azure Run Command runs as NT AUTHORITY\SYSTEM, which is not a SQL administrator on this server.
-- Run AFTER the IIS app pools ReconPortal and ReconPortalTest exist (02-create-site.ps1). Safe to run again.
--
-- What it does, and nothing else:
--   1. Creates the empty AbadareRecon (live) and AbadareReconTest (test) databases (tables come from the deployment).
--   2. Gives each website read/write on its own database only.
--   3. Makes SYSTEM owner of these two databases only, so deployments and backups run from Azure Run Command
--      can create/update the tables and back them up. SYSTEM gets no rights on any other database.
USE [master];
IF DB_ID(N'AbadareRecon') IS NULL CREATE DATABASE [AbadareRecon];
IF DB_ID(N'AbadareReconTest') IS NULL CREATE DATABASE [AbadareReconTest];
GO
ALTER DATABASE [AbadareRecon] SET RECOVERY SIMPLE;
ALTER DATABASE [AbadareReconTest] SET RECOVERY SIMPLE;
GO
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'IIS APPPOOL\ReconPortal')
    CREATE LOGIN [IIS APPPOOL\ReconPortal] FROM WINDOWS;
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'IIS APPPOOL\ReconPortalTest')
    CREATE LOGIN [IIS APPPOOL\ReconPortalTest] FROM WINDOWS;
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'NT AUTHORITY\SYSTEM')
    CREATE LOGIN [NT AUTHORITY\SYSTEM] FROM WINDOWS;
GO
USE [AbadareRecon];
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'IIS APPPOOL\ReconPortal')
    CREATE USER [IIS APPPOOL\ReconPortal] FOR LOGIN [IIS APPPOOL\ReconPortal];
ALTER ROLE db_datareader ADD MEMBER [IIS APPPOOL\ReconPortal];
ALTER ROLE db_datawriter ADD MEMBER [IIS APPPOOL\ReconPortal];
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'NT AUTHORITY\SYSTEM')
    CREATE USER [NT AUTHORITY\SYSTEM] FOR LOGIN [NT AUTHORITY\SYSTEM];
ALTER ROLE db_owner ADD MEMBER [NT AUTHORITY\SYSTEM];
GO
USE [AbadareReconTest];
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'IIS APPPOOL\ReconPortalTest')
    CREATE USER [IIS APPPOOL\ReconPortalTest] FOR LOGIN [IIS APPPOOL\ReconPortalTest];
ALTER ROLE db_datareader ADD MEMBER [IIS APPPOOL\ReconPortalTest];
ALTER ROLE db_datawriter ADD MEMBER [IIS APPPOOL\ReconPortalTest];
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = N'NT AUTHORITY\SYSTEM')
    CREATE USER [NT AUTHORITY\SYSTEM] FOR LOGIN [NT AUTHORITY\SYSTEM];
ALTER ROLE db_owner ADD MEMBER [NT AUTHORITY\SYSTEM];
GO
