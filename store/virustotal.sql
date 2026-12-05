-- VirusTotal auto-scan: run this once in the SQL Editor (it's also in schema.sql).
alter table public.versions add column if not exists scan text not null default '';
alter table public.versions add column if not exists scan_link text not null default '';

-- admins, or the store's own server code (the VirusTotal scanner runs with the service role)
create or replace function public.is_reviewer() returns boolean
language sql stable security definer set search_path = public as
$$ select public.is_admin() or coalesce(auth.role(), '') = 'service_role' $$;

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

grant execute on function public.is_reviewer() to anon, authenticated;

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
