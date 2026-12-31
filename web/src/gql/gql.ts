/* eslint-disable */
import * as types from './graphql';
import type { TypedDocumentNode as DocumentNode } from '@graphql-typed-document-node/core';

/**
 * Map of all GraphQL operations in the project.
 *
 * This map has several performance disadvantages:
 * 1. It is not tree-shakeable, so it will include all operations in the project.
 * 2. It is not minifiable, so the string of a GraphQL query will be multiple times inside the bundle.
 * 3. It does not support dead code elimination, so it will add unused operations.
 *
 * Therefore it is highly recommended to use the babel or swc plugin for production.
 * Learn more about it here: https://the-guild.dev/graphql/codegen/plugins/presets/preset-client#reducing-bundle-size
 */
type Documents = {
    "\n  query Probe {\n    lastRun {\n      latest {\n        id\n      }\n    }\n  }\n": typeof types.ProbeDocument,
    "\n  query HeaderLastRun {\n    lastRun {\n      latest { id state startedAt finishedAt }\n      latestSucceeded { id state startedAt finishedAt }\n    }\n    lastBackup { at name }\n  }\n": typeof types.HeaderLastRunDocument,
    "\n  query JobDetail($id: Long!) {\n    job(id: $id) {\n      item {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n        takenDownAt\n      }\n      descriptionHtml\n      reasons {\n        text\n        points\n      }\n      facts {\n        label\n        value\n      }\n      url\n      applyUrl\n      state\n      applicationId\n    }\n  }\n": typeof types.JobDetailDocument,
    "\n  query ApplicationPage($id: Long!) {\n    application(id: $id) {\n      summary {\n        id\n        jobId\n        company\n        title\n        status\n        appliedOn\n        statusChangedOn\n        resumeVariant\n        whereItStands\n        comp\n        nextStep\n        deadOn\n        manualNeeded\n        source\n      }\n      url\n      legacyNotes\n      repostedOn\n      posting {\n        id\n        title\n        company\n        location\n        paySummary\n        url\n        applyUrl\n        descriptionHtml\n        descriptionText\n        capturedAt\n        source\n      }\n      files {\n        id\n        kind\n        fileName\n        sizeBytes\n        uploadedAt\n      }\n      answers {\n        id\n        position\n        question\n        answer\n      }\n      notes {\n        id\n        on\n        text\n      }\n      contacts {\n        id\n        name\n        role\n        relationship\n        email\n        linkedInUrl\n        note\n      }\n      rounds {\n        summary {\n          ...RoundSummaryFields\n        }\n        prepNotes\n        questionsAsked\n        wentWell\n        weakSpots\n        read\n      }\n      prepHtml\n    }\n  }\n": typeof types.ApplicationPageDocument,
    "\n  query ApplicationsList {\n    applications {\n      inMotion {\n        ...RowFields\n      }\n      pending {\n        ...RowFields\n      }\n      concluded {\n        ...RowFields\n      }\n    }\n  }\n\n  fragment RowFields on ApplicationSummary {\n    id\n    company\n    title\n    status\n    appliedOn\n    statusChangedOn\n    resumeVariant\n    whereItStands\n    nextStep\n    deadOn\n    manualNeeded\n  }\n": typeof types.ApplicationsListDocument,
    "\n  query UpcomingRoundsList {\n    upcomingRounds {\n      company\n      title\n      overdue\n      round {\n        ...RoundSummaryFields\n      }\n    }\n  }\n": typeof types.UpcomingRoundsListDocument,
    "\n  query Inbox($filter: InboxFilterInput, $after: String) {\n    inbox(filter: $filter, first: 25, after: $after) {\n      pageInfo {\n        hasNextPage\n        endCursor\n      }\n      nodes {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n      }\n    }\n  }\n": typeof types.InboxDocument,
    "\n  query InboxCount($filter: InboxFilterInput) {\n    total: inboxCount\n    matching: inboxCount(filter: $filter)\n  }\n": typeof types.InboxCountDocument,
    "\n  query Shortlist {\n    shortlist {\n      jobId\n      score\n      title\n      company\n      location\n      pay\n      ageDays\n      stackHits\n      flags\n      isNew\n      closed\n      takenDownAt\n    }\n  }\n": typeof types.ShortlistDocument,
    "\n  fragment RoundSummaryFields on RoundSummary {\n    id\n    applicationId\n    on\n    at\n    kind\n    format\n    lengthMinutes\n    status\n    title\n    outcome\n    with {\n      id\n      name\n      role\n      relationship\n      email\n      linkedInUrl\n      note\n    }\n  }\n": typeof types.RoundSummaryFieldsFragmentDoc,
    "\n  mutation MarkInterested($jobId: Long!) {\n    markInterested(jobId: $jobId) {\n      undoToken\n    }\n  }\n": typeof types.MarkInterestedDocument,
    "\n  mutation PassJob($jobId: Long!, $excludeCompany: Boolean!) {\n    pass(jobId: $jobId, excludeCompany: $excludeCompany) {\n      undoToken\n    }\n  }\n": typeof types.PassJobDocument,
    "\n  mutation NotForMe($jobId: Long!) {\n    notForMe(jobId: $jobId) {\n      undoToken\n    }\n  }\n": typeof types.NotForMeDocument,
    "\n  mutation UndoAction($jobId: Long!, $undoToken: String!) {\n    undoAction(jobId: $jobId, undoToken: $undoToken) {\n      undone\n      decisionRemoved\n    }\n  }\n": typeof types.UndoActionDocument,
    "\n  query RefreshLastGoodRun {\n    lastRun {\n      latestSucceeded {\n        id\n      }\n    }\n  }\n": typeof types.RefreshLastGoodRunDocument,
};
const documents: Documents = {
    "\n  query Probe {\n    lastRun {\n      latest {\n        id\n      }\n    }\n  }\n": types.ProbeDocument,
    "\n  query HeaderLastRun {\n    lastRun {\n      latest { id state startedAt finishedAt }\n      latestSucceeded { id state startedAt finishedAt }\n    }\n    lastBackup { at name }\n  }\n": types.HeaderLastRunDocument,
    "\n  query JobDetail($id: Long!) {\n    job(id: $id) {\n      item {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n        takenDownAt\n      }\n      descriptionHtml\n      reasons {\n        text\n        points\n      }\n      facts {\n        label\n        value\n      }\n      url\n      applyUrl\n      state\n      applicationId\n    }\n  }\n": types.JobDetailDocument,
    "\n  query ApplicationPage($id: Long!) {\n    application(id: $id) {\n      summary {\n        id\n        jobId\n        company\n        title\n        status\n        appliedOn\n        statusChangedOn\n        resumeVariant\n        whereItStands\n        comp\n        nextStep\n        deadOn\n        manualNeeded\n        source\n      }\n      url\n      legacyNotes\n      repostedOn\n      posting {\n        id\n        title\n        company\n        location\n        paySummary\n        url\n        applyUrl\n        descriptionHtml\n        descriptionText\n        capturedAt\n        source\n      }\n      files {\n        id\n        kind\n        fileName\n        sizeBytes\n        uploadedAt\n      }\n      answers {\n        id\n        position\n        question\n        answer\n      }\n      notes {\n        id\n        on\n        text\n      }\n      contacts {\n        id\n        name\n        role\n        relationship\n        email\n        linkedInUrl\n        note\n      }\n      rounds {\n        summary {\n          ...RoundSummaryFields\n        }\n        prepNotes\n        questionsAsked\n        wentWell\n        weakSpots\n        read\n      }\n      prepHtml\n    }\n  }\n": types.ApplicationPageDocument,
    "\n  query ApplicationsList {\n    applications {\n      inMotion {\n        ...RowFields\n      }\n      pending {\n        ...RowFields\n      }\n      concluded {\n        ...RowFields\n      }\n    }\n  }\n\n  fragment RowFields on ApplicationSummary {\n    id\n    company\n    title\n    status\n    appliedOn\n    statusChangedOn\n    resumeVariant\n    whereItStands\n    nextStep\n    deadOn\n    manualNeeded\n  }\n": types.ApplicationsListDocument,
    "\n  query UpcomingRoundsList {\n    upcomingRounds {\n      company\n      title\n      overdue\n      round {\n        ...RoundSummaryFields\n      }\n    }\n  }\n": types.UpcomingRoundsListDocument,
    "\n  query Inbox($filter: InboxFilterInput, $after: String) {\n    inbox(filter: $filter, first: 25, after: $after) {\n      pageInfo {\n        hasNextPage\n        endCursor\n      }\n      nodes {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n      }\n    }\n  }\n": types.InboxDocument,
    "\n  query InboxCount($filter: InboxFilterInput) {\n    total: inboxCount\n    matching: inboxCount(filter: $filter)\n  }\n": types.InboxCountDocument,
    "\n  query Shortlist {\n    shortlist {\n      jobId\n      score\n      title\n      company\n      location\n      pay\n      ageDays\n      stackHits\n      flags\n      isNew\n      closed\n      takenDownAt\n    }\n  }\n": types.ShortlistDocument,
    "\n  fragment RoundSummaryFields on RoundSummary {\n    id\n    applicationId\n    on\n    at\n    kind\n    format\n    lengthMinutes\n    status\n    title\n    outcome\n    with {\n      id\n      name\n      role\n      relationship\n      email\n      linkedInUrl\n      note\n    }\n  }\n": types.RoundSummaryFieldsFragmentDoc,
    "\n  mutation MarkInterested($jobId: Long!) {\n    markInterested(jobId: $jobId) {\n      undoToken\n    }\n  }\n": types.MarkInterestedDocument,
    "\n  mutation PassJob($jobId: Long!, $excludeCompany: Boolean!) {\n    pass(jobId: $jobId, excludeCompany: $excludeCompany) {\n      undoToken\n    }\n  }\n": types.PassJobDocument,
    "\n  mutation NotForMe($jobId: Long!) {\n    notForMe(jobId: $jobId) {\n      undoToken\n    }\n  }\n": types.NotForMeDocument,
    "\n  mutation UndoAction($jobId: Long!, $undoToken: String!) {\n    undoAction(jobId: $jobId, undoToken: $undoToken) {\n      undone\n      decisionRemoved\n    }\n  }\n": types.UndoActionDocument,
    "\n  query RefreshLastGoodRun {\n    lastRun {\n      latestSucceeded {\n        id\n      }\n    }\n  }\n": types.RefreshLastGoodRunDocument,
};

/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 *
 *
 * @example
 * ```ts
 * const query = graphql(`query GetUser($id: ID!) { user(id: $id) { name } }`);
 * ```
 *
 * The query argument is unknown!
 * Please regenerate the types.
 */
export function graphql(source: string): unknown;

/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query Probe {\n    lastRun {\n      latest {\n        id\n      }\n    }\n  }\n"): (typeof documents)["\n  query Probe {\n    lastRun {\n      latest {\n        id\n      }\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query HeaderLastRun {\n    lastRun {\n      latest { id state startedAt finishedAt }\n      latestSucceeded { id state startedAt finishedAt }\n    }\n    lastBackup { at name }\n  }\n"): (typeof documents)["\n  query HeaderLastRun {\n    lastRun {\n      latest { id state startedAt finishedAt }\n      latestSucceeded { id state startedAt finishedAt }\n    }\n    lastBackup { at name }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query JobDetail($id: Long!) {\n    job(id: $id) {\n      item {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n        takenDownAt\n      }\n      descriptionHtml\n      reasons {\n        text\n        points\n      }\n      facts {\n        label\n        value\n      }\n      url\n      applyUrl\n      state\n      applicationId\n    }\n  }\n"): (typeof documents)["\n  query JobDetail($id: Long!) {\n    job(id: $id) {\n      item {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n        takenDownAt\n      }\n      descriptionHtml\n      reasons {\n        text\n        points\n      }\n      facts {\n        label\n        value\n      }\n      url\n      applyUrl\n      state\n      applicationId\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query ApplicationPage($id: Long!) {\n    application(id: $id) {\n      summary {\n        id\n        jobId\n        company\n        title\n        status\n        appliedOn\n        statusChangedOn\n        resumeVariant\n        whereItStands\n        comp\n        nextStep\n        deadOn\n        manualNeeded\n        source\n      }\n      url\n      legacyNotes\n      repostedOn\n      posting {\n        id\n        title\n        company\n        location\n        paySummary\n        url\n        applyUrl\n        descriptionHtml\n        descriptionText\n        capturedAt\n        source\n      }\n      files {\n        id\n        kind\n        fileName\n        sizeBytes\n        uploadedAt\n      }\n      answers {\n        id\n        position\n        question\n        answer\n      }\n      notes {\n        id\n        on\n        text\n      }\n      contacts {\n        id\n        name\n        role\n        relationship\n        email\n        linkedInUrl\n        note\n      }\n      rounds {\n        summary {\n          ...RoundSummaryFields\n        }\n        prepNotes\n        questionsAsked\n        wentWell\n        weakSpots\n        read\n      }\n      prepHtml\n    }\n  }\n"): (typeof documents)["\n  query ApplicationPage($id: Long!) {\n    application(id: $id) {\n      summary {\n        id\n        jobId\n        company\n        title\n        status\n        appliedOn\n        statusChangedOn\n        resumeVariant\n        whereItStands\n        comp\n        nextStep\n        deadOn\n        manualNeeded\n        source\n      }\n      url\n      legacyNotes\n      repostedOn\n      posting {\n        id\n        title\n        company\n        location\n        paySummary\n        url\n        applyUrl\n        descriptionHtml\n        descriptionText\n        capturedAt\n        source\n      }\n      files {\n        id\n        kind\n        fileName\n        sizeBytes\n        uploadedAt\n      }\n      answers {\n        id\n        position\n        question\n        answer\n      }\n      notes {\n        id\n        on\n        text\n      }\n      contacts {\n        id\n        name\n        role\n        relationship\n        email\n        linkedInUrl\n        note\n      }\n      rounds {\n        summary {\n          ...RoundSummaryFields\n        }\n        prepNotes\n        questionsAsked\n        wentWell\n        weakSpots\n        read\n      }\n      prepHtml\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query ApplicationsList {\n    applications {\n      inMotion {\n        ...RowFields\n      }\n      pending {\n        ...RowFields\n      }\n      concluded {\n        ...RowFields\n      }\n    }\n  }\n\n  fragment RowFields on ApplicationSummary {\n    id\n    company\n    title\n    status\n    appliedOn\n    statusChangedOn\n    resumeVariant\n    whereItStands\n    nextStep\n    deadOn\n    manualNeeded\n  }\n"): (typeof documents)["\n  query ApplicationsList {\n    applications {\n      inMotion {\n        ...RowFields\n      }\n      pending {\n        ...RowFields\n      }\n      concluded {\n        ...RowFields\n      }\n    }\n  }\n\n  fragment RowFields on ApplicationSummary {\n    id\n    company\n    title\n    status\n    appliedOn\n    statusChangedOn\n    resumeVariant\n    whereItStands\n    nextStep\n    deadOn\n    manualNeeded\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query UpcomingRoundsList {\n    upcomingRounds {\n      company\n      title\n      overdue\n      round {\n        ...RoundSummaryFields\n      }\n    }\n  }\n"): (typeof documents)["\n  query UpcomingRoundsList {\n    upcomingRounds {\n      company\n      title\n      overdue\n      round {\n        ...RoundSummaryFields\n      }\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query Inbox($filter: InboxFilterInput, $after: String) {\n    inbox(filter: $filter, first: 25, after: $after) {\n      pageInfo {\n        hasNextPage\n        endCursor\n      }\n      nodes {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n      }\n    }\n  }\n"): (typeof documents)["\n  query Inbox($filter: InboxFilterInput, $after: String) {\n    inbox(filter: $filter, first: 25, after: $after) {\n      pageInfo {\n        hasNextPage\n        endCursor\n      }\n      nodes {\n        jobId\n        score\n        title\n        company\n        location\n        pay\n        ageDays\n        stackHits\n        flags\n        isNew\n        closed\n      }\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query InboxCount($filter: InboxFilterInput) {\n    total: inboxCount\n    matching: inboxCount(filter: $filter)\n  }\n"): (typeof documents)["\n  query InboxCount($filter: InboxFilterInput) {\n    total: inboxCount\n    matching: inboxCount(filter: $filter)\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query Shortlist {\n    shortlist {\n      jobId\n      score\n      title\n      company\n      location\n      pay\n      ageDays\n      stackHits\n      flags\n      isNew\n      closed\n      takenDownAt\n    }\n  }\n"): (typeof documents)["\n  query Shortlist {\n    shortlist {\n      jobId\n      score\n      title\n      company\n      location\n      pay\n      ageDays\n      stackHits\n      flags\n      isNew\n      closed\n      takenDownAt\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  fragment RoundSummaryFields on RoundSummary {\n    id\n    applicationId\n    on\n    at\n    kind\n    format\n    lengthMinutes\n    status\n    title\n    outcome\n    with {\n      id\n      name\n      role\n      relationship\n      email\n      linkedInUrl\n      note\n    }\n  }\n"): (typeof documents)["\n  fragment RoundSummaryFields on RoundSummary {\n    id\n    applicationId\n    on\n    at\n    kind\n    format\n    lengthMinutes\n    status\n    title\n    outcome\n    with {\n      id\n      name\n      role\n      relationship\n      email\n      linkedInUrl\n      note\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  mutation MarkInterested($jobId: Long!) {\n    markInterested(jobId: $jobId) {\n      undoToken\n    }\n  }\n"): (typeof documents)["\n  mutation MarkInterested($jobId: Long!) {\n    markInterested(jobId: $jobId) {\n      undoToken\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  mutation PassJob($jobId: Long!, $excludeCompany: Boolean!) {\n    pass(jobId: $jobId, excludeCompany: $excludeCompany) {\n      undoToken\n    }\n  }\n"): (typeof documents)["\n  mutation PassJob($jobId: Long!, $excludeCompany: Boolean!) {\n    pass(jobId: $jobId, excludeCompany: $excludeCompany) {\n      undoToken\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  mutation NotForMe($jobId: Long!) {\n    notForMe(jobId: $jobId) {\n      undoToken\n    }\n  }\n"): (typeof documents)["\n  mutation NotForMe($jobId: Long!) {\n    notForMe(jobId: $jobId) {\n      undoToken\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  mutation UndoAction($jobId: Long!, $undoToken: String!) {\n    undoAction(jobId: $jobId, undoToken: $undoToken) {\n      undone\n      decisionRemoved\n    }\n  }\n"): (typeof documents)["\n  mutation UndoAction($jobId: Long!, $undoToken: String!) {\n    undoAction(jobId: $jobId, undoToken: $undoToken) {\n      undone\n      decisionRemoved\n    }\n  }\n"];
/**
 * The graphql function is used to parse GraphQL queries into a document that can be used by GraphQL clients.
 */
export function graphql(source: "\n  query RefreshLastGoodRun {\n    lastRun {\n      latestSucceeded {\n        id\n      }\n    }\n  }\n"): (typeof documents)["\n  query RefreshLastGoodRun {\n    lastRun {\n      latestSucceeded {\n        id\n      }\n    }\n  }\n"];

export function graphql(source: string) {
  return (documents as any)[source] ?? {};
}

export type DocumentType<TDocumentNode extends DocumentNode<any, any>> = TDocumentNode extends DocumentNode<  infer TType,  any>  ? TType  : never;