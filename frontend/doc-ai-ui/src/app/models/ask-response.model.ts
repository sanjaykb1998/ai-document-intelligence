import { SearchResult } from './search-result.model';

export interface AskResponse {
  answer: string;
  sources: SearchResult[];
}

export interface ChatTurn {
  role: 'user' | 'assistant';
  content: string;
}

export interface ChatMessage extends ChatTurn {
  sources?: string[];
}
