-- Sample sales in the shared database: several tenants in the same tables.
-- Loaded as the table owner with RLS disabled only for this load.
alter table sales disable row level security;
insert into sales (tenant_id, description, amount) values
    (5617, 'Business lunch', 185.00),
    (5617, 'Family grill platter', 640.00),
    (4100, 'Phone top-up', 50.00),
    (4100, 'Rice 5 lb', 72.50),
    (9999, 'Sale of a suspended customer', 10.00);
alter table sales enable row level security;
