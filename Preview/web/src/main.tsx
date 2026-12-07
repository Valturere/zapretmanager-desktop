import { createRoot } from 'react-dom/client';
import { App } from './App';
import { mock } from './mock';
import './styles/theme.css';
import './styles/controls.css';
import './styles/layout.css';
import './styles/pages.css';
import './styles/reports.css';

const resume = window.previewResume;
delete window.previewResume;
if (resume) mock.restore(resume.snapshot);
createRoot(document.getElementById('root')!).render(<App adapter={mock} initialPage={resume?.page} />);
