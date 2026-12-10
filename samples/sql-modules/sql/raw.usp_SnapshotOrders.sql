-- Keeps a copy of the target as it stood before the coming load, for comparison. On the flow's first run
-- the target does not exist yet, so the procedure checks for it before reading it.
CREATE OR ALTER PROCEDURE raw.usp_SnapshotOrders
AS
BEGIN
    SET NOCOUNT ON;

    IF OBJECT_ID('raw.Orders') IS NULL
        RETURN;

    DROP TABLE IF EXISTS raw.Orders_Previous;
    SELECT * INTO raw.Orders_Previous FROM raw.Orders;
END
