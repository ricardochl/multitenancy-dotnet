-- Catalog database · cells, databases and tenants
-- Migration script: applied once, in order (for example with DbUp).

create schema if not exists catalog;

-- A cell is one deployment: the shared infrastructure or a dedicated one.
create table catalog.cells (
    cell_id      text primary key,
    description  text not null,
    api_url      text not null
);

-- A business database. Passwords never live here: only the NAME of the connection
-- string the application looks up in its configuration or secrets manager.
create table catalog.databases (
    database_id            text primary key,
    cell_id                text not null references catalog.cells,
    description            text not null,
    write_connection_name  text not null,   -- ConnectionStrings:<write_connection_name>
    read_connection_name   text             -- read replica; null = use the write one
);

create table catalog.tenants (
    tenant_id    bigint primary key,
    name         text     not null,
    -- 1 shared · 2 dedicated database · 3 dedicated infrastructure · 4 customer-hosted
    tier         smallint not null check (tier between 1 and 4),
    status       text     not null default 'active' check (status in ('active', 'migrating', 'suspended')),
    database_id  text     not null references catalog.databases,
    plan         text     not null,
    created_at   timestamptz not null default now(),
    updated_at   timestamptz not null default now()
);

-- Catalog version: bumped on every change. Applications poll it every few
-- seconds and only reload when it changed.
create table catalog.version (
    id     smallint primary key default 1 check (id = 1),
    value  bigint   not null
);
insert into catalog.version values (1, 1);

create table catalog.audit_log (
    id          bigserial primary key,
    changed_at  timestamptz not null default now(),
    changed_by  text        not null,
    table_name  text        not null,
    operation   text        not null,
    old_row     jsonb,
    new_row     jsonb
);

create function catalog.on_change() returns trigger
language plpgsql as $$
begin
    insert into catalog.audit_log (changed_by, table_name, operation, old_row, new_row)
    values (
        coalesce(nullif(current_setting('app.user_id', true), ''), session_user),
        tg_table_name,
        tg_op,
        case when tg_op in ('UPDATE', 'DELETE') then to_jsonb(old) end,
        case when tg_op in ('INSERT', 'UPDATE') then to_jsonb(new) end
    );
    update catalog.version set value = value + 1 where id = 1;
    return coalesce(new, old);
end $$;

create trigger audit after insert or update or delete on catalog.cells
    for each row execute function catalog.on_change();
create trigger audit after insert or update or delete on catalog.databases
    for each row execute function catalog.on_change();
create trigger audit after insert or update or delete on catalog.tenants
    for each row execute function catalog.on_change();

-- Suspend, mark as migrating or reactivate a tenant.
create function catalog.set_tenant_status(p_tenant_id bigint, p_status text)
returns void language sql as $$
    update catalog.tenants set status = p_status, updated_at = now() where tenant_id = p_tenant_id;
$$;

-- Role used by applications: read only.
do $$ begin
    if not exists (select from pg_roles where rolname = 'catalog_reader') then
        create role catalog_reader login password 'catalog_reader';
    end if;
end $$;
grant usage on schema catalog to catalog_reader;
grant select on all tables in schema catalog to catalog_reader;
alter default privileges in schema catalog grant select on tables to catalog_reader;
