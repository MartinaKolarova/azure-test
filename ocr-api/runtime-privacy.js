'use strict';

function configureRuntimePrivacy() {
  // Run before importing SDKs: HTTP debug traces can include bodies and URLs.
  process.env.AZURE_LOG_LEVEL = '';
  process.env.DEBUG = '';
  process.env.OPENAI_LOG = 'off';
}

// A timeout can occur after the model accepted/billed a request. Do not silently
// repeat generation in the SDK; a new user request is an explicit retry.
const modelClientOptions = Object.freeze({ logLevel: 'off', timeout: 30000, maxRetries: 0 });
module.exports = { configureRuntimePrivacy, modelClientOptions };
