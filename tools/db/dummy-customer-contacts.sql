-- Dummy contacts for the individual-SMS / corporate-email flow (synthetic data only).
-- Run it on a THROWAWAY SQL Server database. Mobile numbers are placeholders:
-- replace +3579900000x with YOUR OWN number before switching sending on, never a stranger's number.
IF DB_ID('Verso_Contacts_Dev') IS NULL CREATE DATABASE Verso_Contacts_Dev;
GO
USE Verso_Contacts_Dev;
GO
IF OBJECT_ID('dbo.CustomerContacts') IS NOT NULL DROP TABLE dbo.CustomerContacts;
CREATE TABLE dbo.CustomerContacts (
    AccountID   nvarchar(20)  NOT NULL PRIMARY KEY,
    Name        nvarchar(100) NOT NULL,
    AccountType nvarchar(20)  NOT NULL,
    Mobile      nvarchar(20)  NULL,   -- international format, e.g. +35799000001
    Email       nvarchar(200) NULL
);
INSERT INTO dbo.CustomerContacts (AccountID, Name, AccountType, Mobile, Email) VALUES
('1001', 'John Smith',                  'Individual', '+35799000001', NULL),
('1002', 'Mary Johnson',                'Individual', '+35799000002', NULL),
('1003', 'David Brown',                 'Individual', '+35799000003', NULL),
('1004', 'Sarah Wilson',                'Individual', '+35799000004', NULL),
('C001', 'ABC Technologies Ltd',        'Corporate',  NULL, 'finance@abc-tech.example.com'),
('C002', 'Global Finance Corp',         'Corporate',  NULL, 'accounts@global-finance.example.com'),
('C003', 'XYZ Solutions Ltd',           'Corporate',  NULL, 'treasury@xyz-solutions.example.com'),
('C004', 'International Trading Group', 'Corporate',  NULL, 'ap@intl-trading.example.com');
GO
-- A read-only login for the Verso database connection (the connection's login MUST be read-only, ADR 0019):
-- CREATE LOGIN verso_reader WITH PASSWORD = '<choose one>';
-- USE Verso_Contacts_Dev; CREATE USER verso_reader FOR LOGIN verso_reader; ALTER ROLE db_datareader ADD MEMBER verso_reader;
