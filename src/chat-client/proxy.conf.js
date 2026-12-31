const target = process.env.ORCHESTRATOR_URL || 'http://localhost:5100';
module.exports = {
  '/work-updates': { target, ws: true },
  '/api': { target, secure: false, timeout: 330000, proxyTimeout: 330000 }
};
