-- Sample sales in the dedicated deployment of the warehouse chain (tier 3).
alter table sales disable row level security;
insert into sales (tenant_id, description, amount) values
    (6001, 'Pallet of water', 1200.00),
    (6002, 'Cleaning supplies', 310.00);
alter table sales enable row level security;
