-- Sample sales for the customer-hosted deployment (tier 4). Two tenants of the same
-- customer share their own database; RLS keeps them apart.
alter table sales disable row level security;
insert into sales (tenant_id, description, amount) values
    (8001, 'Downtown branch: breakfast', 95.00),
    (8002, 'Airport branch: coffee', 40.00);
alter table sales enable row level security;
