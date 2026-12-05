-- FlippyOS App Store: Supabase schema (v2, with app authors).
-- Run once in the Supabase SQL editor of a NEW project. Safe to run again (it only creates what's missing and
-- replaces functions, triggers, policies and the view).
--
-- Who can do what:
--   * Players (the mod, with the public anon/publishable key) READ the catalog view and DOWNLOAD approved files.
--   * Authors sign up in the developer portal (store/portal) and publish their own apps: name, icon, description,
--     installation guide, and versions (a mod DLL or a web app address).
--   * Every version starts as 'pending'. Only an admin (you) approves it; until then players never see it.
--     Approved files can't be replaced (no update policy on the bucket), and the mod checks each download's
--     SHA-256 against the catalog, so a swapped file is never installed.
--
-- After you sign up in the portal yourself, make yourself the admin (Table editor > admins > insert your user id),
-- or run:   insert into public.admins (id) select id from auth.users where email = 'YOUR_EMAIL';

-- ------------------------------------------------------------------ tables

create table if not exists public.authors (
  id          uuid primary key references auth.users on delete cascade,
  name        text not null check (char_length(name) between 2 and 32),
  created_at  timestamptz not null default now()
);

create table if not exists public.admins (
  id uuid primary key references auth.users on delete cascade
);

create table if not exists public.apps (
  id           text primary key check (id ~ '^[a-z0-9][a-z0-9-]{1,39}$'),   -- 'flip-notes'
  owner        uuid not null default auth.uid() references public.authors on delete cascade,
  name         text not null check (char_length(name) between 1 and 24),
  tagline      text not null default '' check (char_length(tagline) <= 80),
  description  text not null default '' check (char_length(description) <= 4000),
  guide        text not null default '' check (char_length(guide) <= 8000),  -- shown on the app's store page
  kind         text not null check (kind in ('mod', 'web')),
  icon_path    text,                                                      -- path in the 'icons' bucket
  featured     boolean not null default false,
  created_at   timestamptz not null default now(),
  updated_at   timestamptz not null default now()
);

create table if not exists public.versions (
  id            bigint generated always as identity primary key,
  app_id        text not null references public.apps on delete cascade,
  version       text not null check (version ~ '^[0-9]+(\.[0-9]+){0,3}$'),
  web_url       text check (web_url is null or web_url ~ '^https://'),    -- web apps
  folder        text,                                                     -- mods: BepInEx\plugins\<folder>
  file_name     text,                                                     -- mods: the .dll
  storage_path  text,                                                     -- mods: path in the 'apps' bucket
  sha256        text check (sha256 is null or sha256 ~ '^[0-9a-f]{64}$'),
  size_bytes    bigint,
  notes         text not null default '' check (char_length(notes) <= 2000),
  status        text not null default 'pending' check (status in ('pending', 'approved', 'rejected')),
  review_note   text not null default '',
  created_at    timestamptz not null default now(),
  unique (app_id, version)
);
-- the VirusTotal scan (store/functions/scan-version): '' | 'scanning' | 'clean 0/70' | 'flagged 3/70' | 'error: ...'
alter table public.versions add column if not exists scan text not null default '';
alter table public.versions add column if not exists scan_link text not null default '';

-- ------------------------------------------------------------------ helpers (security definer: no RLS loops)

create or replace function public.is_admin() returns boolean
language sql stable security definer set search_path = public as
$$ select exists (select 1 from public.admins where id = auth.uid()) $$;

-- admins, or the store's own server code (the VirusTotal scanner runs with the service role)
create or replace function public.is_reviewer() returns boolean
language sql stable security definer set search_path = public as
$$ select public.is_admin() or coalesce(auth.role(), '') = 'service_role' $$;

create or replace function public.owns_app(app text) returns boolean
language sql stable security definer set search_path = public as
$$ select exists (select 1 from public.apps where id = app and owner = auth.uid()) $$;

create or replace function public.app_is_live(app text) returns boolean
language sql stable security definer set search_path = public as
$$ select exists (select 1 from public.versions where app_id = app and status = 'approved') $$;

-- ------------------------------------------------------------------ rules authors can't get around

create or replace function public.apps_guard() returns trigger
language plpgsql security definer set search_path = public as $$
begin
  if public.is_admin() then
    new.updated_at := now();
    return new;
  end if;
  if tg_op = 'INSERT' then
    -- FlippyOS's own app ids are reserved
    if new.id in ('camera','claude','gemini','chatgpt','photos','settings','fihsoccer','chrome','youtube','tiktok',
                  'appstore','flippyos','store','home','lock') then
      raise exception 'the app id "%" is reserved', new.id;
    end if;
    new.owner := auth.uid();
    new.featured := false;
  else
    new.id := old.id;
    new.owner := old.owner;
    new.featured := old.featured;
    new.kind := old.kind;
  end if;
  if new.icon_path is not null and new.icon_path not like new.owner::text || '/%' then
    raise exception 'the icon must be one of your own uploads';
  end if;
  new.updated_at := now();
  return new;
end $$;

drop trigger if exists apps_guard on public.apps;
create trigger apps_guard before insert or update on public.apps for each row execute function public.apps_guard();

create or replace function public.versions_guard() returns trigger
language plpgsql security definer set search_path = public as $$
declare
  a public.apps;
begin
  select * into a from public.apps where id = new.app_id;
  if not found then raise exception 'no such app'; end if;

  if not public.is_reviewer() then
    if tg_op = 'UPDATE' then
      if old.status <> 'pending' then raise exception 'a reviewed version can''t be changed; publish a new version'; end if;
      new.app_id := old.app_id;
      new.scan := old.scan;
      new.scan_link := old.scan_link;
    else
      new.scan := '';
      new.scan_link := '';
    end if;
    new.status := 'pending';
    new.review_note := '';
  end if;

  if a.kind = 'web' then
    if new.web_url is null then raise exception 'a web app needs its https address'; end if;
    new.folder := null; new.file_name := null; new.storage_path := null; new.sha256 := null; new.size_bytes := null;
  else
    if new.folder is null or new.file_name is null or new.storage_path is null or new.sha256 is null or new.size_bytes is null then
      raise exception 'a mod version needs its file (folder, file name, path, SHA-256, size)';
    end if;
    if new.folder !~ '^[A-Za-z0-9][A-Za-z0-9._ -]{0,63}$' or new.folder ~ '\.\.' or new.folder ~ '\.$'
       or lower(new.folder) in ('flippyos','bepinex','core','interop','patchers','config','unity-libs') then
      raise exception 'bad plugin folder name';
    end if;
    if new.file_name !~* '^[A-Za-z0-9][A-Za-z0-9._ -]{0,60}\.dll$' then raise exception 'the file must be a .dll'; end if;
    if new.storage_path not like a.owner::text || '/' || a.id || '/%' then raise exception 'the file must be your own upload'; end if;
    -- one plugin folder belongs to one app forever (no app can overwrite another app's mod)
    if exists (select 1 from public.versions v where lower(v.folder) = lower(new.folder) and v.app_id <> new.app_id) then
      raise exception 'the plugin folder "%" already belongs to another app', new.folder;
    end if;
    new.web_url := null;
  end if;
  return new;
end $$;

drop trigger if exists versions_guard on public.versions;
create trigger versions_guard before insert or update on public.versions for each row execute function public.versions_guard();

-- ------------------------------------------------------------------ row level security

alter table public.authors enable row level security;
alter table public.admins enable row level security;
alter table public.apps enable row level security;
alter table public.versions enable row level security;

drop policy if exists "authors: everyone reads" on public.authors;
create policy "authors: everyone reads" on public.authors for select using (true);
drop policy if exists "authors: create yourself" on public.authors;
create policy "authors: create yourself" on public.authors for insert to authenticated with check (id = auth.uid());
drop policy if exists "authors: rename yourself" on public.authors;
create policy "authors: rename yourself" on public.authors for update to authenticated using (id = auth.uid()) with check (id = auth.uid());

drop policy if exists "admins: see yourself" on public.admins;
create policy "admins: see yourself" on public.admins for select to authenticated using (id = auth.uid());

drop policy if exists "apps: live, own or admin" on public.apps;
create policy "apps: live, own or admin" on public.apps for select
  using (public.app_is_live(id) or owner = auth.uid() or public.is_admin());
drop policy if exists "apps: authors create" on public.apps;
create policy "apps: authors create" on public.apps for insert to authenticated
  with check (exists (select 1 from public.authors where id = auth.uid()));
drop policy if exists "apps: owner or admin edits" on public.apps;
create policy "apps: owner or admin edits" on public.apps for update to authenticated
  using (owner = auth.uid() or public.is_admin());
drop policy if exists "apps: owner or admin deletes" on public.apps;
create policy "apps: owner or admin deletes" on public.apps for delete to authenticated
  using (owner = auth.uid() or public.is_admin());

drop policy if exists "versions: approved, own or admin" on public.versions;
create policy "versions: approved, own or admin" on public.versions for select
  using (status = 'approved' or public.owns_app(app_id) or public.is_admin());
drop policy if exists "versions: owner adds" on public.versions;
create policy "versions: owner adds" on public.versions for insert to authenticated
  with check (public.owns_app(app_id) or public.is_admin());
drop policy if exists "versions: owner edits pending, admin reviews" on public.versions;
create policy "versions: owner edits pending, admin reviews" on public.versions for update to authenticated
  using (public.owns_app(app_id) or public.is_admin());
drop policy if exists "versions: owner deletes pending, admin any" on public.versions;
create policy "versions: owner deletes pending, admin any" on public.versions for delete to authenticated
  using ((public.owns_app(app_id) and status = 'pending') or public.is_admin());

-- ------------------------------------------------------------------ what the mod reads: each app's newest approved version

create or replace view public.catalog with (security_invoker = true) as
select distinct on (a.id)
  a.id, a.name, au.name as author, a.tagline, a.description, a.guide, a.kind, a.icon_path, a.featured,
  v.version, v.web_url, v.folder, v.file_name, v.storage_path, v.sha256, v.size_bytes, v.created_at as updated_at
from public.apps a
join public.authors au on au.id = a.owner
join public.versions v on v.app_id = a.id and v.status = 'approved'
order by a.id, v.created_at desc;

grant select on public.catalog to anon, authenticated;

-- Newer Supabase projects don't grant table access to the API roles by default. RLS above still decides
-- which rows each role may see or change; these grants only open the doors that the policies guard.
grant usage on schema public to anon, authenticated;
grant select on public.authors, public.apps, public.versions to anon, authenticated;
grant insert, update on public.authors to authenticated;
grant insert, update, delete on public.apps, public.versions to authenticated;
grant select on public.admins to authenticated;
grant usage on all sequences in schema public to authenticated;
grant execute on function public.is_admin(), public.is_reviewer(), public.owns_app(text), public.app_is_live(text) to anon, authenticated;

-- ------------------------------------------------------------------ files

-- mod files: public downloads, up to 50 MB; icons: PNG/JPG up to 1 MB
insert into storage.buckets (id, name, public, file_size_limit)
values ('apps', 'apps', true, 52428800)
on conflict (id) do update set public = true, file_size_limit = excluded.file_size_limit;
insert into storage.buckets (id, name, public, file_size_limit, allowed_mime_types)
values ('icons', 'icons', true, 1048576, array['image/png', 'image/jpeg'])
on conflict (id) do update set public = true, file_size_limit = excluded.file_size_limit, allowed_mime_types = excluded.allowed_mime_types;

-- authors upload only into their own folder (<user id>/...). Mod files can never be replaced or deleted by authors
-- (no update/delete policy): a new version is a new file. Icons can be replaced.
drop policy if exists "authors upload their own files" on storage.objects;
create policy "authors upload their own files" on storage.objects for insert to authenticated
  with check (bucket_id in ('apps', 'icons') and (storage.foldername(name))[1] = auth.uid()::text);
drop policy if exists "authors replace their own icons" on storage.objects;
create policy "authors replace their own icons" on storage.objects for update to authenticated
  using (bucket_id = 'icons' and (storage.foldername(name))[1] = auth.uid()::text);
drop policy if exists "authors delete their own icons" on storage.objects;
create policy "authors delete their own icons" on storage.objects for delete to authenticated
  using (bucket_id = 'icons' and (storage.foldername(name))[1] = auth.uid()::text);
drop policy if exists "authors see their own files" on storage.objects;
create policy "authors see their own files" on storage.objects for select to authenticated
  using (bucket_id in ('apps', 'icons') and ((storage.foldername(name))[1] = auth.uid()::text or public.is_admin()));
drop policy if exists "admins manage app files" on storage.objects;
create policy "admins manage app files" on storage.objects for all to authenticated
  using (bucket_id in ('apps', 'icons') and public.is_admin());

-- every new version starts the scanner by itself (no webhook to click together). Needs pg_net (on in every project).
create extension if not exists pg_net with schema extensions;

create or replace function public.scan_new_version() returns trigger
language plpgsql security definer set search_path = public as $$
begin
  perform net.http_post(
    url := 'https://rysbqbfkburokhzrgmzj.supabase.co/functions/v1/scan-version',
    body := jsonb_build_object('record', jsonb_build_object('id', new.id)),
    headers := '{"Content-Type": "application/json"}'::jsonb
  );
  return new;
end $$;

drop trigger if exists scan_new_version on public.versions;
create trigger scan_new_version after insert on public.versions for each row execute function public.scan_new_version();
