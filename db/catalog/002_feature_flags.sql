-- Catalog database · feature flags
-- Same schema and same version as tenants: applications load everything together.

create table catalog.feature_flags (
    flag_key     text primary key check (flag_key ~ '^[a-z0-9_]+$'),
    description  text        not null,
    default_on   boolean     not null default false,
    percentage   smallint    not null default 0 check (percentage between 0 and 100),
    tiers        smallint[]  not null default '{}',
    plans        text[]      not null default '{}',
    kill_switch  boolean     not null default false,  -- emergency off: wins over everything
    owner        text        not null,
    remove_by    date,                                -- when the flag is expected to be deleted
    created_at   timestamptz not null default now(),
    updated_at   timestamptz not null default now()
);

create table catalog.feature_flag_overrides (
    flag_key    text    not null references catalog.feature_flags on delete cascade,
    tenant_id   bigint  not null references catalog.tenants,
    enabled     boolean not null,
    reason      text    not null,
    created_at  timestamptz not null default now(),
    primary key (flag_key, tenant_id)
);

create trigger audit after insert or update or delete on catalog.feature_flags
    for each row execute function catalog.on_change();
create trigger audit after insert or update or delete on catalog.feature_flag_overrides
    for each row execute function catalog.on_change();

-- Admin functions. An internal admin screen, when it exists, calls these same functions.
create function catalog.flag_create(p_key text, p_description text, p_owner text, p_remove_by date default null)
returns void language sql as $$
    insert into catalog.feature_flags (flag_key, description, owner, remove_by)
    values (p_key, p_description, p_owner, p_remove_by);
$$;

create function catalog.flag_override(p_key text, p_tenant_id bigint, p_enabled boolean, p_reason text)
returns void language sql as $$
    insert into catalog.feature_flag_overrides (flag_key, tenant_id, enabled, reason)
    values (p_key, p_tenant_id, p_enabled, p_reason)
    on conflict (flag_key, tenant_id)
    do update set enabled = excluded.enabled, reason = excluded.reason, created_at = now();
$$;

create function catalog.flag_remove_override(p_key text, p_tenant_id bigint)
returns void language sql as $$
    delete from catalog.feature_flag_overrides where flag_key = p_key and tenant_id = p_tenant_id;
$$;

create function catalog.flag_set_percentage(p_key text, p_percentage smallint)
returns void language sql as $$
    update catalog.feature_flags set percentage = p_percentage, updated_at = now() where flag_key = p_key;
$$;

create function catalog.flag_set_targets(p_key text, p_tiers smallint[], p_plans text[])
returns void language sql as $$
    update catalog.feature_flags set tiers = p_tiers, plans = p_plans, updated_at = now() where flag_key = p_key;
$$;

create function catalog.flag_kill(p_key text)
returns void language sql as $$
    update catalog.feature_flags set kill_switch = true, updated_at = now() where flag_key = p_key;
$$;

create function catalog.flag_restore(p_key text)
returns void language sql as $$
    update catalog.feature_flags set kill_switch = false, updated_at = now() where flag_key = p_key;
$$;

grant select on catalog.feature_flags, catalog.feature_flag_overrides to catalog_reader;
