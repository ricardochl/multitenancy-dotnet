-- Business database · the SAME script is applied to the shared database and to every dedicated one.
-- Every business table has tenant_id NOT NULL and forced row-level security.

create schema if not exists sec;

-- The tenant of the current session. The library sets it on every connection
-- (set_config('app.tenant_id', ...)). Without it, RLS returns no rows.
create function sec.current_tenant() returns bigint
language sql stable as $$
    select nullif(current_setting('app.tenant_id', true), '')::bigint
$$;

create table sales (
    id           bigserial primary key,
    tenant_id    bigint        not null,
    description  text          not null,
    amount       numeric(12,2) not null,
    sold_at      timestamptz   not null default now()
);
create index ix_sales_tenant on sales (tenant_id, sold_at desc);

alter table sales enable row level security;
alter table sales force row level security;
create policy tenant_isolation on sales
    using (tenant_id = sec.current_tenant())
    with check (tenant_id = sec.current_tenant());

-- Application role: no BYPASSRLS and not the owner of the tables.
do $$ begin
    if not exists (select from pg_roles where rolname = 'app_business') then
        create role app_business login password 'app_business' nobypassrls;
    end if;
end $$;
grant usage on schema public, sec to app_business;
grant select, insert, update, delete on sales to app_business;
grant usage on sequence sales_id_seq to app_business;
grant execute on function sec.current_tenant() to app_business;
