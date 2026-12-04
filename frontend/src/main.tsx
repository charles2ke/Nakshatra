import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import './index.css';
import App from './App';
import { PersonaProvider } from './context/PersonaContext';
import { LocaleProvider } from './i18n/LocaleContext';
import { applyTheme, storedTheme, systemTheme } from './theme';

// index.html already set the theme before the first paint; this keeps it right if that script did not run.
applyTheme(storedTheme() ?? systemTheme());

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <PersonaProvider>
      <LocaleProvider>
        <App />
      </LocaleProvider>
    </PersonaProvider>
  </StrictMode>,
);
