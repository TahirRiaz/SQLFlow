-- Orders per day over the flow's target. A view is bound to its tables when SQL Server creates it, so the
-- flow deploys it once raw.Orders exists.
CREATE VIEW raw.v_OrdersByDay
AS
SELECT CAST(OrderDate AS date) AS OrderDay, COUNT_BIG(*) AS OrderCount
FROM raw.Orders
GROUP BY CAST(OrderDate AS date);
