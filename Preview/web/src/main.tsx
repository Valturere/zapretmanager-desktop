import { createRoot } from 'react-dom/client';
import { App } from './App';
import './styles/theme.css';
import './styles/controls.css';
import './styles/layout.css';
import './styles/pages.css';

createRoot(document.getElementById('root')!).render(<App />);
