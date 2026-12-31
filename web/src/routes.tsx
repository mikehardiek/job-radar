import { Outlet, createBrowserRouter } from 'react-router';
import Header from './components/Header';
import Inbox from './pages/Inbox';
import JobDetail from './pages/JobDetail';
import Login from './pages/Login';
import Shortlist from './pages/Shortlist';
import Applications from './pages/Applications';
import Application from './pages/Application';

function Shell() {
  return (
    <>
      <Header />
      <Outlet />
    </>
  );
}

export const routes = [
  { path: '/login', element: <Login /> },
  {
    element: <Shell />,
    children: [
      { path: '/', element: <Inbox /> },
      { path: '/jobs/:id', element: <JobDetail /> },
      { path: '/shortlist', element: <Shortlist /> },
      { path: '/applications', element: <Applications /> },
      { path: '/applications/:id', element: <Application /> },
    ],
  },
];

export function createAppRouter() {
  return createBrowserRouter(routes);
}
