const target = process.env.ORCHESTRATOR_URL || 'http://localhost:5100';
module.exports = {
  '/work-updates': { target: process.env.FULFILLMENT_URL || 'http://localhost:5104', ws: true },
  '/api': { target, secure: false, timeout: 330000, proxyTimeout: 330000 }
};
