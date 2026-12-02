-- Sample sales in the dedicated database of Restaurant Group.
alter table sales disable row level security;
insert into sales (tenant_id, description, amount) values
    (7001, 'Menu of the day', 150.00),
    (7001, 'Corporate catering', 4800.00);
alter table sales enable row level security;
