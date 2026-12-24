import { Component, ElementRef, HostListener, OnDestroy, OnInit, ViewChild, computed, effect, inject, signal } from '@angular/core';
import { CommonModule } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { RouterLink, ActivatedRoute, Router } from '@angular/router';
import { Subject, Subscription, of } from 'rxjs';
import { catchError, debounceTime, distinctUntilChanged, switchMap } from 'rxjs/operators';
import { ProductService } from '../../../core/services/product.service';
import { CartService } from '../../../core/services/cart.service';
import { AiService } from '../../../core/services/ai.service';
import { ProductDto, CategoryDto, FilterOptionsDto, FilterState } from '../../../core/models/product.model';

type SortOption = '' | 'newest' | 'popular' | 'price_asc' | 'price_desc';

@Component({
  selector: 'app-shop',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  templateUrl: './shop.component.html',
  styleUrl: './shop.component.scss'
})
export class ShopComponent implements OnInit, OnDestroy {
  @ViewChild('shopSearchBox') shopSearchBox?: ElementRef<HTMLElement>;

  private productService = inject(ProductService);
  private cartService = inject(CartService);
  private aiService = inject(AiService);
  private route = inject(ActivatedRoute);
  private router = inject(Router);

  // State Signals (Strict Typing)
  products = signal<ProductDto[]>([]);
  categories = signal<CategoryDto[]>([]);
  filterOptions = signal<FilterOptionsDto>({ brands: [], availableSpecs: {}, minPrice: 0, maxPrice: 0 });
  
  isLoading = signal<boolean>(false);
  isMobileFilterOpen = signal<boolean>(false);
  isAiSemanticMode = signal<boolean>(false);
  totalPages = signal<number>(1);
  totalProducts = signal<number>(0);

  searchInput = signal<string>('');
  sortBy = signal<SortOption>('');
  quickSuggestions = signal<ProductDto[]>([]);
  showQuickSuggestions = signal<boolean>(false);

  private searchSubject = new Subject<string>();
  private searchSub?: Subscription;
  private lastAutoAiQuery = '';

  // Core Filter State
  filterState = signal<FilterState>({
    categoryId: null,
    categoryName: null,
    searchQuery: '',
    brands: [],
    minPrice: null,
    maxPrice: null,
    selectedSpecs: {},
    page: 1,
    limit: 12
  });

  // Allowed Filters Configuration to prevent sidebar clutter
  private allowedSpecsConfig: { [category: string]: string[] } = {
    'Notebook': ['processors', 'memory', 'storage', 'video graphics', 'display', 'screen size', 'operating system'],
    'Graphics Card': ['gpu series', 'gpu model', 'memory size'],
    'Monitor': ['resolution', 'refresh rate', 'panel type', 'screen size'],
    'Mouse': ['interface', 'sensor technology', 'color']
  };

  // Computed Values
  specKeys = computed(() => {
    const allKeys = Object.keys(this.filterOptions().availableSpecs);
    const catName = this.filterState().categoryName;
    
    if (!catName) return [];

    const allowed = this.allowedSpecsConfig[catName];
    if (!allowed) {
      return allKeys.filter(k => k.toLowerCase() === 'color' || k.toLowerCase() === 'brand');
    }

    return allKeys.filter(key => allowed.includes(key.toLowerCase()));
  });
  hasActiveFilters = computed(() => {
    const s = this.filterState();
    return !!s.categoryName || s.brands.length > 0 || Object.keys(s.selectedSpecs).length > 0 || this.isAiSemanticMode();
  });

  constructor() {
    // Reactive: Whenever filterState or sortBy changes, fetch products
    effect(() => {
      const state = this.filterState();
      const sort = this.sortBy();
      if (!this.isAiSemanticMode()) {
        this.fetchProducts(state, sort);
      }
    }, { allowSignalWrites: true });
  }

  ngOnInit(): void {
    this.loadCategories();
    this.loadFilterOptions(null);

    this.searchSub = this.searchSubject
      .pipe(
        debounceTime(280),
        distinctUntilChanged(),
        switchMap((term) => {
          const trimmed = term.trim();
          this.isAiSemanticMode.set(false);
          this.lastAutoAiQuery = '';
          this.filterState.update(s => ({ ...s, searchQuery: trimmed, page: 1 }));
          if (trimmed.length < 2) {
            return of([] as ProductDto[]);
          }
          return this.productService
            .getProducts({ page: 1, limit: 5, searchQuery: trimmed, onlyActive: true })
            .pipe(
              catchError(() => of(null)),
              switchMap((res) => of(res?.data ?? []))
            );
        })
      )
      .subscribe((items) => {
        this.quickSuggestions.set(items);
        if (this.searchInput().trim().length >= 2) {
          this.showQuickSuggestions.set(items.length > 0);
        }
      });

    // Read initial query params from URL (category, q, ai)
    this.route.queryParams.subscribe(params => {
      if (params['category']) {
        this.selectCategoryByName(params['category']);
      }
      if (params['q'] !== undefined) {
        const q = String(params['q'] || '').trim();
        this.searchInput.set(q);
        this.showQuickSuggestions.set(false);
        this.filterState.update(s => ({ ...s, searchQuery: q, page: 1 }));
        if (params['ai'] === '1' && q) {
          this.runAiSemanticSearch();
        }
      }
    });
  }

  ngOnDestroy(): void {
    this.searchSub?.unsubscribe();
  }

  @HostListener('document:click', ['$event'])
  onDocumentClick(event: Event): void {
    const target = event.target as Node | null;
    if (this.shopSearchBox?.nativeElement && target && !this.shopSearchBox.nativeElement.contains(target)) {
      this.showQuickSuggestions.set(false);
    }
  }

  // --- API Calls ---
  private fetchProducts(state: FilterState, sort: SortOption = this.sortBy()) {
    this.isLoading.set(true);
    this.productService
      .getProducts({ ...state, sortBy: sort || undefined, onlyActive: true })
      .subscribe({
        next: (res) => {
          const trimmedQuery = state.searchQuery.trim();
          if (
            res.data.length === 0 &&
            trimmedQuery.length >= 3 &&
            !this.isAiSemanticMode() &&
            this.lastAutoAiQuery !== trimmedQuery
          ) {
            this.lastAutoAiQuery = trimmedQuery;
            this.runAiSemanticSearch();
            return;
          }
          this.products.set(res.data);
          this.totalPages.set(res.totalPages);
          this.totalProducts.set(res.total);
          this.isLoading.set(false);
        },
        error: (err) => {
          console.error('Failed to load products', err);
          this.isLoading.set(false);
        }
      });
  }

  runAiSemanticSearch() {
    const q = this.searchInput().trim() || this.filterState().searchQuery.trim();
    this.showQuickSuggestions.set(false);
    if (!q) {
      this.isAiSemanticMode.set(false);
      this.fetchProducts(this.filterState());
      return;
    }

    this.isAiSemanticMode.set(true);
    this.isLoading.set(true);
    this.aiService
      .semanticSearch({
        query: q,
        categoryName: this.filterState().categoryName || undefined,
        topK: 12,
        onlyInStock: false
      })
      .subscribe({
      next: (matches) => {
        const mapped: ProductDto[] = matches.map(m => ({
          id: m.id,
          sku: m.sku,
          name: m.name,
          brand: m.brand,
          modelName: m.modelName,
          description: m.description,
          price: m.price,
          cost: m.cost,
          onHandQuantity: m.onHandQuantity,
          reservedQuantity: m.reservedQuantity,
          availableQuantity: m.availableQuantity,
          tags: m.tags || [],
          status: 'ACTIVE',
          isFeatured: false,
          soldCount: 0,
          viewCount: 0,
          specifications: m.specifications,
          categoryId: m.categoryId,
          categoryName: m.categoryName,
          image: m.imageUrl ? { url: m.imageUrl, publicId: '' } : undefined
        }));
        this.products.set(mapped);
        this.totalProducts.set(mapped.length);
        this.totalPages.set(1);
        this.isLoading.set(false);
      },
      error: () => {
        this.isAiSemanticMode.set(false);
        this.fetchProducts(this.filterState());
      }
    });
  }

  private loadCategories() {
    this.productService.getCategories(true).subscribe(res => this.categories.set(res));
  }

  private loadFilterOptions(categoryName: string | null) {
    this.productService.getFilterOptions(categoryName).subscribe(res => {
      this.filterOptions.set(res);
    });
  }

  // --- Actions ---
  onSearchChange(query: string) {
    this.searchInput.set(query);
    if (query.trim().length < 2) {
      this.quickSuggestions.set([]);
      this.showQuickSuggestions.set(false);
    }
    this.searchSubject.next(query);
  }

  onSearchFocus() {
    if (this.searchInput().trim().length >= 2 && this.quickSuggestions().length > 0) {
      this.showQuickSuggestions.set(true);
    }
  }

  submitSearch() {
    const q = this.searchInput().trim();
    this.showQuickSuggestions.set(false);
    this.isAiSemanticMode.set(false);
    this.lastAutoAiQuery = '';
    this.filterState.update(s => ({ ...s, searchQuery: q, page: 1 }));
  }

  clearSearch() {
    this.searchInput.set('');
    this.quickSuggestions.set([]);
    this.showQuickSuggestions.set(false);
    this.isAiSemanticMode.set(false);
    this.lastAutoAiQuery = '';
    this.filterState.update(s => ({ ...s, searchQuery: '', page: 1 }));
  }

  selectQuickSuggestion(productId: string) {
    this.showQuickSuggestions.set(false);
    this.router.navigate(['/product', productId]);
  }

  onSortChange(sort: SortOption) {
    this.isAiSemanticMode.set(false);
    this.sortBy.set(sort);
  }

  selectCategoryByName(catName: string | null) {
    this.isAiSemanticMode.set(false);
    this.filterState.update(s => ({ 
      ...s, 
      categoryName: catName, 
      page: 1, 
      brands: [], // Reset filters on category change
      selectedSpecs: {},
      minPrice: null,
      maxPrice: null
    }));
    this.loadFilterOptions(catName); // Load specific specs for this category

    // Update URL quietly
    if (catName) {
      this.router.navigate([], { queryParams: { category: catName }, queryParamsHandling: 'merge' });
    } else {
      this.router.navigate([], { queryParams: { category: null }, queryParamsHandling: 'merge' });
    }
  }

  toggleBrand(brand: string) {
    this.isAiSemanticMode.set(false);
    this.filterState.update(s => {
      const newBrands = s.brands.includes(brand) 
        ? s.brands.filter(b => b !== brand) 
        : [...s.brands, brand];
      return { ...s, brands: newBrands, page: 1 };
    });
  }

  toggleSpec(specKey: string, value: string) {
    this.isAiSemanticMode.set(false);
    this.filterState.update(s => {
      const currentSelected = s.selectedSpecs[specKey] || [];
      const newSelected = currentSelected.includes(value)
        ? currentSelected.filter(v => v !== value)
        : [...currentSelected, value];
        
      const newSpecs = { ...s.selectedSpecs };
      if (newSelected.length > 0) {
        newSpecs[specKey] = newSelected;
      } else {
        delete newSpecs[specKey]; // Clean up empty arrays
      }
      return { ...s, selectedSpecs: newSpecs, page: 1 };
    });
  }

  applyPriceRange(min: number | null, max: number | null) {
    this.isAiSemanticMode.set(false);
    this.filterState.update(s => ({ ...s, minPrice: min, maxPrice: max, page: 1 }));
  }

  clearFilters() {
    this.searchInput.set('');
    this.sortBy.set('');
    this.quickSuggestions.set([]);
    this.showQuickSuggestions.set(false);
    this.lastAutoAiQuery = '';
    this.isAiSemanticMode.set(false);
    this.filterState.update(s => ({ ...s, searchQuery: '' }));
    this.selectCategoryByName(null);
  }

  changePage(page: number) {
    if (page >= 1 && page <= this.totalPages()) {
      this.filterState.update(s => ({ ...s, page }));
      window.scrollTo({ top: 0, behavior: 'smooth' });
    }
  }

  toggleMobileFilter() {
    this.isMobileFilterOpen.update(val => !val);
  }

  // --- UI Helpers ---
  getSpecPreview(specs: Record<string, unknown> | null | undefined): string[] {
    if (!specs) return [];
    
    const targetSpecs = (specs['specifications'] as Record<string, unknown>) || specs;
    
    const ignoredKeys = ['__v', 'tags', 'brand', 'brands', 'image', 'status', 'createdAt', 'updatedAt', 'category', 'description', 'modelName', 'isFeatured', 'soldCount', 'viewCount'];
    
    const validKeys = Object.keys(targetSpecs)
      .filter(key => !ignoredKeys.includes(key) && !key.startsWith('_') && typeof targetSpecs[key] !== 'object');
      
    return validKeys.slice(0, 3).map(key => `${key}: ${targetSpecs[key]}`);
  }

  addToCart(product: ProductDto) {
    this.cartService.addToCart(product, 1);
  }
}
