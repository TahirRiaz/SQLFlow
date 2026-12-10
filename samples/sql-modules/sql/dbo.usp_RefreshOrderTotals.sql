/****** Object:  StoredProcedure [dbo].[usp_RefreshOrderTotals]    Scripted from SQL Server Management Studio ******/
SET ANSI_NULLS ON
GO
SET QUOTED_IDENTIFIER ON
GO
-- Rebuilds the per-customer order totals. The file is the script SSMS writes for "Script Procedure as
-- CREATE To"; SQLFlow deploys it with CREATE OR ALTER, so the procedure keeps its permissions.
CREATE PROCEDURE [dbo].[usp_RefreshOrderTotals]
AS
BEGIN
    SET NOCOUNT ON;

    IF OBJECT_ID('dbo.OrderTotals') IS NULL
        CREATE TABLE dbo.OrderTotals
        (
            CustomerID  int            NOT NULL PRIMARY KEY,
            OrderCount  int            NOT NULL,
            TotalAmount decimal(19, 4) NOT NULL
        );

    TRUNCATE TABLE dbo.OrderTotals;

    INSERT INTO dbo.OrderTotals (CustomerID, OrderCount, TotalAmount)
    SELECT o.CustomerID, COUNT(*), SUM(o.Amount)
    FROM dbo.Orders AS o
    GROUP BY o.CustomerID;
END
GO
