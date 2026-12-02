-- Catalog database · tenant ID ranges
-- Tenant IDs must be unique across ALL deployments. A customer-hosted deployment (tier 4) writes the IDs
-- of its tenants in its own configuration, so without a reservation it could pick an ID that belongs to
-- someone else. A range reserves IDs for one cell; nobody else can use them.

create table catalog.tenant_id_ranges (
    cell_id  text   not null references catalog.cells,
    id_from  bigint not null,
    id_to    bigint not null,
    note     text,
    primary key (cell_id, id_from),
    check (id_from > 0 and id_from <= id_to),
    -- two ranges can never overlap, not even between cells
    exclude using gist (int8range(id_from, id_to, '[]') with &&)
);

create trigger audit after insert or update or delete on catalog.tenant_id_ranges
    for each row execute function catalog.on_change();

-- A tenant must live in a cell that owns its ID:
--   - an ID inside a range reserved for another cell is refused;
--   - a cell that has ranges can only hold IDs inside them.
-- Cells with no ranges (the shared one) can use any ID that is not reserved.
create function catalog.check_tenant_id_range() returns trigger
language plpgsql as $$
declare v_cell text;
begin
    select cell_id into v_cell from catalog.databases where database_id = new.database_id;

    if exists (select 1 from catalog.tenant_id_ranges r
               where new.tenant_id between r.id_from and r.id_to and r.cell_id <> v_cell) then
        raise exception 'Tenant ID % is reserved for another cell (not %)', new.tenant_id, v_cell;
    end if;

    if exists (select 1 from catalog.tenant_id_ranges where cell_id = v_cell)
       and not exists (select 1 from catalog.tenant_id_ranges r
                       where r.cell_id = v_cell and new.tenant_id between r.id_from and r.id_to) then
        raise exception 'Tenant ID % is outside the ranges reserved for cell %', new.tenant_id, v_cell;
    end if;

    return new;
end $$;

create trigger tenant_id_range before insert or update of tenant_id, database_id on catalog.tenants
    for each row execute function catalog.check_tenant_id_range();

-- Reserve a range for a cell. Fails if it overlaps another one or if a tenant of another cell already uses it.
create function catalog.reserve_tenant_ids(p_cell_id text, p_from bigint, p_to bigint, p_note text default null)
returns void language plpgsql as $$
begin
    if exists (select 1 from catalog.tenants t
               join catalog.databases d using (database_id)
               where t.tenant_id between p_from and p_to and d.cell_id <> p_cell_id) then
        raise exception 'A tenant of another cell already uses an ID between % and %', p_from, p_to;
    end if;
    insert into catalog.tenant_id_ranges (cell_id, id_from, id_to, note) values (p_cell_id, p_from, p_to, p_note);
end $$;

grant select on catalog.tenant_id_ranges to catalog_reader;
