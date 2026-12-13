import { useCallback, useEffect, useMemo, useRef, useState } from 'react';
import { createApiClient, toProblemDetails } from './api/client';
import { ROLE_PRESETS, type ActorContext, type ProblemDetails } from './api/types';
import { ComplianceConsole } from './components/ComplianceConsole';
import { ErrorBanner } from './components/ErrorBanner';
import { RoleSwitcher } from './components/RoleSwitcher';
import { SupportQuery } from './components/SupportQuery';

type HealthState = 'checking' | 'connected' | 'unavailable';
type WorkspaceTab = 'compliance' | 'support';

export function App() {
  const [health, setHealth] = useState<HealthState>('checking');
  const [actorContext, setActorContext] = useState<ActorContext>(ROLE_PRESETS[0]);
  const [activeTab, setActiveTab] = useState<WorkspaceTab>('compliance');
  const [problem, setProblem] = useState<ProblemDetails | null>(null);
  const [activeMerchants, setActiveMerchants] = useState<string[]>([]);

  const actorRef = useRef(actorContext);
  actorRef.current = actorContext;
  const isMountedRef = useRef(true);
  const merchantsSeqRef = useRef(0);

  useEffect(() => {
    isMountedRef.current = true;
    return () => {
      isMountedRef.current = false;
    };
  }, []);

  const client = useMemo(() => createApiClient(() => actorRef.current), []);

  useEffect(() => {
    let cancelled = false;
    client
      .getHealth()
      .then((res) => {
        if (!cancelled) {
          setHealth(res.status === 'ok' ? 'connected' : 'unavailable');
        }
      })
      .catch(() => {
        if (!cancelled) {
          setHealth('unavailable');
        }
      });

    return () => {
      cancelled = true;
    };
  }, [client]);

  const refreshActiveMerchants = useCallback(async () => {
    const seq = ++merchantsSeqRef.current;
    try {
      const list = await client.listActiveMerchants();
      if (isMountedRef.current && seq === merchantsSeqRef.current) {
        setActiveMerchants(list);
      }
    } catch (err) {
      if (isMountedRef.current && seq === merchantsSeqRef.current) {
        setProblem(toProblemDetails(err));
      }
    }
  }, [client]);

  useEffect(() => {
    if (activeTab === 'support') {
      void refreshActiveMerchants();
    }
  }, [activeTab, actorContext, refreshActiveMerchants]);

  return (
    <main className="shell">
      <header className="header">
        <div>
          <h1>AuraMarket Policy RAG</h1>
          <p className="subtitle">
            Governed policy management and fail-closed retrieval over active merchant policies.
          </p>
        </div>
        <span className={`badge badge-${health}`}>API Health: {health}</span>
      </header>

      <RoleSwitcher value={actorContext} onChange={setActorContext} />

      <ErrorBanner problem={problem} onDismiss={() => setProblem(null)} />

      <nav className="tabs-bar" role="tablist" aria-label="Workspace Views">
        <button
          type="button"
          role="tab"
          aria-selected={activeTab === 'compliance'}
          className={`tab-btn${activeTab === 'compliance' ? ' active' : ''}`}
          onClick={() => setActiveTab('compliance')}
        >
          Compliance Console
        </button>
        <button
          type="button"
          role="tab"
          aria-selected={activeTab === 'support'}
          className={`tab-btn${activeTab === 'support' ? ' active' : ''}`}
          onClick={() => setActiveTab('support')}
        >
          Support Query
        </button>
      </nav>

      {activeTab === 'compliance' && (
        <ComplianceConsole
          client={client}
          actorContext={actorContext}
          onError={setProblem}
        />
      )}

      {activeTab === 'support' && (
        <SupportQuery
          client={client}
          actorContext={actorContext}
          merchants={activeMerchants}
          onError={setProblem}
        />
      )}
    </main>
  );
}

export default App;
