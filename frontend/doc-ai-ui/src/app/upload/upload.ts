import { Component, OnInit, ChangeDetectorRef, ElementRef, ViewChild } from '@angular/core';
import { CommonModule } from '@angular/common';
import { Document } from '../models/document.model';
import { AskResponse, ChatMessage } from '../models/ask-response.model';
import { Observable, BehaviorSubject, combineLatest, map, timeout, finalize } from 'rxjs';
import { FormsModule } from '@angular/forms';
import { DocumentService } from '../services/document';
import { AuthService } from '../services/auth';
import { Router } from '@angular/router';

@Component({
  selector: 'app-upload',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './upload.html',
  styleUrls: ['./upload.css']
})
export class UploadComponent implements OnInit {

  @ViewChild('chatThread') private chatThread?: ElementRef<HTMLElement>;

  selectedFile: File | null = null;
  message = '';
  chatQuery = '';
  chatMessage = '';
  chatMessages: ChatMessage[] = [];
  selectedDocumentIds = new Set<string>();
  isAsking = false;

  private documentsSubject = new BehaviorSubject<Document[]>([]);
  documents$ = this.documentsSubject.asObservable();
  processedDocuments$ = this.documents$.pipe(
    map(docs => docs.filter(d => d.status === 'Processed'))
  );
  searchText$ = new BehaviorSubject<string>('');
  filteredDocuments$: Observable<Document[]>;
  loggedInUsername = '';
  isTextModalOpen = false;
  modalTitle = '';
  modalText = '';

  constructor(
    private documentService: DocumentService,
    private authService: AuthService,
    private router: Router,
    private cdr: ChangeDetectorRef
  ) {
    this.filteredDocuments$ = combineLatest([
      this.documents$,
      this.searchText$
    ]).pipe(
      map(([docs, search]) =>
        docs.filter(d =>
          d.fileName.toLowerCase().includes(search.toLowerCase()) ||
          (d.extractedText &&
            d.extractedText.toLowerCase().includes(search.toLowerCase()))
        )
      )
    );
  }

  ngOnInit(): void {
    this.loadLoggedInUser();
    this.loadDocuments();
  }

  private loadLoggedInUser() {
    this.loggedInUsername = this.authService.getUsername();
    this.authService.getCurrentUser().subscribe({
      next: (user) => {
        if (user?.username) {
          this.loggedInUsername = user.username;
          this.authService.saveUsername(user.username);
          this.cdr.detectChanges();
        }
      },
      error: () => {}
    });
  }

  loadDocuments() {
    this.documentService.getDocuments().subscribe({
      next: (docs) => this.documentsSubject.next(docs),
      error: () => {
        this.message = 'Could not refresh documents list';
      }
    });
  }

  onSearchChange(value: string) {
    this.searchText$.next(value);
  }

  askQuestion() {
    if (this.isAsking) {
      return;
    }

    const query = this.chatQuery.trim();
    if (!query) {
      this.chatMessage = 'Enter a question to ask';
      return;
    }

    const history = this.chatMessages.map(({ role, content }) => ({ role, content }));
    this.chatMessages.push({ role: 'user', content: query });
    this.chatQuery = '';
    this.chatMessage = '';
    this.isAsking = true;
    this.scrollChatToBottom();

    this.documentService.askQuestion(query, history, [...this.selectedDocumentIds]).pipe(
      timeout(30000),
      finalize(() => {
        this.isAsking = false;
        this.cdr.detectChanges();
        this.scrollChatToBottom();
      })
    ).subscribe({
      next: (response: AskResponse) => {
        this.chatMessages.push({
          role: 'assistant',
          content: response?.answer || 'No answer was returned by the server.',
          sources: Array.from(new Set((response?.sources ?? []).map(s => s.fileName).filter(name => !!name)))
        });
      },
      error: () => {
        this.chatMessage = 'Could not generate an answer. Please try again.';
      }
    });
  }

  newChat() {
    this.chatMessages = [];
    this.chatMessage = '';
  }

  toggleDocument(id: string) {
    if (!this.selectedDocumentIds.delete(id)) {
      this.selectedDocumentIds.add(id);
    }
  }

  clearDocumentSelection() {
    this.selectedDocumentIds.clear();
  }

  private scrollChatToBottom() {
    setTimeout(() => {
      const thread = this.chatThread?.nativeElement;
      if (thread) {
        thread.scrollTop = thread.scrollHeight;
      }
    });
  }

  onFileSelected(event: any) {
    this.selectedFile = event.target.files[0];
  }

  upload() {
    if (!this.selectedFile) return;

    this.message = 'Uploading...';

    this.documentService.uploadDocument(this.selectedFile).subscribe({
      next: () => {
        this.message = 'Upload successful';
        this.selectedFile = null;
        this.loadDocuments();
        setTimeout(() => this.loadDocuments(), 1200);
      },
      error: () => this.message = 'Upload failed'
    });
  }

  logout() {
    this.authService.logout().subscribe({
      next: () => this.router.navigate(['/']),
      error: () => this.router.navigate(['/'])
    });
  }

  viewText(doc: Document) {
    this.modalTitle = doc.fileName;
    this.modalText = doc.extractedText || 'Text not extracted yet. Please try again later.';
    this.isTextModalOpen = true;
  }

  downloadDocument(doc: Document) {
    this.documentService.downloadDocument(doc.id).subscribe({
      next: (blob) => {
        const url = window.URL.createObjectURL(blob);
        const anchor = document.createElement('a');
        anchor.href = url;
        anchor.download = doc.fileName;
        anchor.click();
        window.URL.revokeObjectURL(url);
      },
      error: () => {
        this.message = 'Download failed';
      }
    });
  }

  deleteDocument(doc: Document) {
    const confirmed = window.confirm(`Delete "${doc.fileName}"? This cannot be undone.`);
    if (!confirmed) {
      return;
    }

    this.documentService.deleteDocument(doc.id).subscribe({
      next: () => {
        this.message = 'Document deleted';
        this.selectedDocumentIds.delete(doc.id);
        this.loadDocuments();
      },
      error: () => {
        this.message = 'Delete failed';
      }
    });
  }

  closeTextModal() {
    this.isTextModalOpen = false;
    this.modalTitle = '';
    this.modalText = '';
  }
}
