import { Component, ElementRef, HostListener, OnDestroy, OnInit, ViewChild, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { Router, RouterModule } from '@angular/router';
import { Subject, Subscription, of } from 'rxjs';
import { catchError, debounceTime, distinctUntilChanged, switchMap } from 'rxjs/operators';
import { CartService } from '../../core/services/cart.service';
import { StorefrontAuthService } from '../../core/services/storefront-auth.service';
import { ProductService } from '../../core/services/product.service';
import { ProductDto } from '../../core/models/product.model';
import { AiChatWidgetComponent } from '../../shared/components/ai-chat-widget/ai-chat-widget.component';

@Component({
  selector: 'app-storefront-layout',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterModule, AiChatWidgetComponent],
  templateUrl: './storefront-layout.component.html',
  styleUrl: './storefront-layout.component.scss'
})
export class StorefrontLayoutComponent implements OnInit, OnDestroy {
  @ViewChild('searchWrapper') searchWrapper?: ElementRef<HTMLElement>;

  cartService = inject(CartService);
  authService = inject(StorefrontAuthService);
  private productService = inject(ProductService);
  private router = inject(Router);

  navSearchQuery = '';
  suggestions = signal<ProductDto[]>([]);
  isSearchingNav = signal<boolean>(false);
  showDropdown = signal<boolean>(false);

  private searchSubject = new Subject<string>();
  private searchSub?: Subscription;

  ngOnInit(): void {
    this.searchSub = this.searchSubject
      .pipe(
        debounceTime(250),
        distinctUntilChanged(),
        switchMap((term) => {
          const trimmed = term.trim();
          if (trimmed.length < 2) {
            this.isSearchingNav.set(false);
            return of([] as ProductDto[]);
          }
          this.isSearchingNav.set(true);
          return this.productService
            .getProducts({ page: 1, limit: 5, searchQuery: trimmed, onlyActive: true })
            .pipe(
              catchError(() => of(null)),
              switchMap((res) => of(res?.data ?? []))
            );
        })
      )
      .subscribe((items) => {
        this.suggestions.set(items);
        this.isSearchingNav.set(false);
        this.showDropdown.set(this.navSearchQuery.trim().length >= 2);
      });
  }

  ngOnDestroy(): void {
    this.searchSub?.unsubscribe();
  }

  @HostListener('document:click', ['$event'])
  onDocumentClick(event: Event): void {
    const target = event.target as Node | null;
    if (this.searchWrapper?.nativeElement && target && !this.searchWrapper.nativeElement.contains(target)) {
      this.showDropdown.set(false);
    }
  }

  onNavSearchInput(value: string): void {
    this.navSearchQuery = value;
    if (value.trim().length < 2) {
      this.suggestions.set([]);
      this.showDropdown.set(false);
    }
    this.searchSubject.next(value);
  }

  onNavSearchFocus(): void {
    if (this.navSearchQuery.trim().length >= 2) {
      this.showDropdown.set(true);
    }
  }

  clearNavSearch(): void {
    this.navSearchQuery = '';
    this.suggestions.set([]);
    this.showDropdown.set(false);
  }

  submitNavSearch(useAi = false): void {
    const q = this.navSearchQuery.trim();
    this.showDropdown.set(false);
    if (!q) {
      this.router.navigate(['/shop']);
      return;
    }
    this.router.navigate(['/shop'], {
      queryParams: useAi ? { q, ai: '1' } : { q }
    });
  }

  selectSuggestion(productId: string): void {
    this.showDropdown.set(false);
    this.router.navigate(['/product', productId]);
  }
}
