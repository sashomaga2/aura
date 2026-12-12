import { useEffect, useState } from 'react';

type HealthState = 'checking' | 'connected' | 'unavailable';

export function App() {
  const [health, setHealth] = useState<HealthState>('checking');

  useEffect(() => {
    let cancelled = false;
    fetch('/health')
      .then((res) => {
        if (!cancelled) {
          setHealth(res.ok ? 'connected' : 'unavailable');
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
  }, []);

  return (
    <main className="shell">
      <header className="header">
        <div>
          <h1>AuraMarket Policy RAG</h1>
          <p className="subtitle">
            Governed policy management and fail-closed retrieval over active merchant policies.
          </p>
        </div>
        <span className={`badge badge-${health}`}>
          API Health: {health}
        </span>
      </header>
      <section className="card">
        <h2>Workspace Scaffold Ready</h2>
        <p>
          Compliance Console, Support Query, Role Switcher, and Leak-Check Demo modules will be
          mounted here as governance and retrieval APIs come online.
        </p>
      </section>
    </main>
  );
}

export default App;
