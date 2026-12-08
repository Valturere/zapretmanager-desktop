import { ArrowDownToLine, ArrowUpRight, Search } from 'lucide-react';
import { useEffect, useId, useState } from 'react';
import { sendToHost } from '../contract';
import type { ReleasePage } from '../contract';
import type { ZapretInstallation, ZapretRelease } from '../model';
import { releaseOrder } from '../releases';
import { Button, Callout, Input, Switch } from '../ui/primitives';
import { ScrollArea } from '../ui/ScrollArea';
import type { Workspace } from '../workspace';
import { runZapretVersion } from './Components';

const dates = new Intl.DateTimeFormat('ru', { day: 'numeric', month: 'short', year: 'numeric', timeZone: 'UTC' });

export function releaseActionLabel(release: ZapretRelease, current: ZapretInstallation | null) {
  const order = current ? releaseOrder(release, current.version) : null;
  if (order === 0) return `Переустановить ${release.version}`;
  if ((order ?? 0) > 0) return `Обновить до ${release.version}`;
  return `Установить ${release.version}`;
}

export function releaseNotes(release: ZapretRelease, current: ZapretInstallation | null) {
  if (!current) return [];
  const notes = [];
  if ((releaseOrder(release, current.version) ?? 0) < 0) {
    notes.push(`Понижение версии с ${current.version} до ${release.version}. Кнопка обновления останется доступна.`);
  }
  if (release.engine && release.engine.generation !== current.engine.generation) {
    notes.push(`Ядро сменится с ${current.engine.executable} на ${release.engine.executable}. Набор профилей может измениться.`);
    notes.push('Будет создана резервная копия текущей сборки. Её можно восстановить через «Откатить».');
  }
  return notes;
}

export function openReleasePicker(ctx: Workspace) {
  const current = ctx.state.components.zapret.installation;
  ctx.dialog({
    title: 'Выбрать версию Zapret', wide: true,
    description: ctx.preview ? 'Демонстрационный каталог Flowseal.' : 'Опубликованные сборки Flowseal. Совместимость проверяется при распаковке.',
    body: close => <ReleasePicker ctx={ctx} current={current} close={close} />,
  });
}

function ReleasePicker({ ctx, current, close }: {
  ctx: Workspace; current: ZapretInstallation | null; close: () => void;
}) {
  const radioGroup = useId();
  const [query, setQuery] = useState('');
  const [includePrerelease, setIncludePrerelease] = useState(false);
  const [cursor, setCursor] = useState<string>();
  const [retry, setRetry] = useState(0);
  const [data, setData] = useState<ReleasePage | null>(null);
  const [pending, setPending] = useState(true);
  const [error, setError] = useState('');
  const [tag, setTag] = useState('');
  const selected = data?.releases.find(release => release.tag === tag);
  const notes = selected ? releaseNotes(selected, current) : [];
  const load = ctx.loadZapretReleases;

  useEffect(() => {
    const request = new AbortController();
    setPending(true);
    setError('');
    void load({ includePrerelease, query, cursor }, request.signal).then(result => {
      if (request.signal.aborted) return;
      setData(previous => cursor && previous ? { ...result, releases: [...previous.releases, ...result.releases] } : result);
      setPending(false);
    }, reason => {
      if (request.signal.aborted) return;
      setError(reason instanceof Error ? reason.message : 'Каталог релизов недоступен.');
      setPending(false);
    });
    return () => request.abort();
  }, [includePrerelease, query, cursor, retry, load]);

  function resetResults() {
    setCursor(undefined);
    setTag('');
    setData(null);
    setError('');
    setPending(true);
  }

  return <>
    <div className="release-toolbar">
      <div className="search-field"><Search size={15} aria-hidden />
        <Input label="Найти версию" type="search" value={query} placeholder="Найти версию"
          onChange={event => { resetResults(); setQuery(event.target.value); }} />
      </div>
      <div className="release-filter"><span>Показывать предварительные версии</span>
        <Switch label="Показывать предварительные версии" checked={includePrerelease} onChange={value => {
          resetResults(); setIncludePrerelease(value);
        }} />
      </div>
    </div>
    <ScrollArea label="Релизы Zapret" className="release-scroll">
      {data?.releases.length ? <table className="release-table" aria-label="Релизы Flowseal">
        <thead><tr><th scope="col">Версия</th><th scope="col">Публикация</th><th scope="col">Канал</th><th scope="col">Архив и совместимость</th></tr></thead>
        <tbody>{data.releases.map(release => {
          const enabled = !!release.archive && release.compatibility.supported;
          const installed = current?.version === release.version;
          return <tr key={release.tag} data-selected={release.tag === tag}>
            <th scope="row"><label className="release-choice">
              <input type="radio" name={radioGroup} value={release.tag} checked={release.tag === tag}
                aria-label={release.version} disabled={!enabled} onChange={() => setTag(release.tag)} />
              <span className="mono">{release.version}</span>
            </label>
            {(installed || release.tag === data.latestStableTag) && <small className="release-mark">
              {[installed && 'Установлена', release.tag === data.latestStableTag && 'Последняя стабильная'].filter(Boolean).join(' · ')}
            </small>}</th>
            <td><time dateTime={release.publishedAt}>{dates.format(new Date(release.publishedAt))}</time></td>
            <td>{release.prerelease ? 'Предварительный' : 'Стабильный'}</td>
            <td>{!release.compatibility.supported ? release.compatibility.reason : release.archive ? 'ZIP доступен' : 'Нет подходящего ZIP'}</td>
          </tr>;
        })}</tbody>
      </table> : !pending && !error && <div className="release-state">{query ? 'По этой версии ничего не найдено.' : 'В каталоге пока нет релизов.'}</div>}
      {pending && <p className="release-state" role="status">Загружаем релизы…</p>}
      {error && <div className="release-state" role="status"><p>{error}</p><Button onClick={() => setRetry(value => value + 1)}>Повторить попытку</Button></div>}
      {data?.nextCursor && !pending && !error &&
        <div className="release-state"><Button onClick={() => setCursor(data.nextCursor)}>Ещё релизы</Button></div>}
    </ScrollArea>
    {!!notes.length && <div className="release-notes"><Callout>{notes.map(note => <p key={note}>{note}</p>)}</Callout></div>}
    <footer className="dialog-actions">
      <Button kind="quiet" icon={ArrowUpRight} onClick={() => sendToHost({ type: 'openLink', id: 'zapret' })}>Релизы Flowseal</Button>
      <Button onClick={close}>Отмена</Button>
      <Button kind="primary" icon={ArrowDownToLine} disabled={!selected || pending}
        onClick={() => { if (selected) { close(); void runZapretVersion(ctx, { action: 'manual', tag: selected.tag }); } }}>
        {selected ? releaseActionLabel(selected, current) : 'Установить версию'}
      </Button>
    </footer>
  </>;
}
