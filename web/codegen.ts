import type { CodegenConfig } from '@graphql-codegen/cli';

// Reads the committed schema file; live introspection is refused by the depth limit.
const config: CodegenConfig = {
  schema: 'schema.graphql',
  documents: ['src/**/*.{ts,tsx}', '!src/gql/**/*'],
  ignoreNoDocuments: true,
  generates: {
    './src/gql/': {
      preset: 'client',
      presetConfig: { fragmentMasking: false },
      config: {
        enumsAsTypes: true,
        useTypeImports: true,
        scalars: { Long: 'number', LocalDate: 'string', DateTime: 'string' },
      },
    },
  },
};

export default config;
